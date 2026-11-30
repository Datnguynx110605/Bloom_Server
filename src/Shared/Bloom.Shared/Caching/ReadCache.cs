using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Bloom.Shared.Observability;
using Bloom.Shared.Persistence;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Bloom.Shared.Caching;

/// <summary>Histogram <c>{service}_read_seconds</c> of the cached read endpoints, split by <c>endpoint</c> and <c>cache</c> (hit | miss).</summary>
public sealed class ReadMetrics(IMeterFactory meterFactory, BloomOptions options)
{
    private readonly Histogram<double> _read = meterFactory.Create(BloomMetrics.MeterName).CreateHistogram<double>($"{options.ServiceName}_read_seconds", "s");

    public void Record(string endpoint, bool hit, double seconds) =>
        _read.Record(seconds, new("endpoint", endpoint), new("cache", hit ? "hit" : "miss"));
}

public static class BloomRedis
{
    public static IConnectionMultiplexer Connect(string configuration)
    {
        var redis = ConfigurationOptions.Parse(configuration);
        redis.AbortOnConnectFail = false; // start and serve while Redis is down (plan R10)
        redis.ConnectTimeout = 1000;
        redis.AsyncTimeout = 1000;
        redis.SyncTimeout = 1000; // commands queued while disconnected time out by this one, not AsyncTimeout
        return ConnectionMultiplexer.Connect(redis);
    }
}

/// <summary>
/// Cache-aside reads over Redis. Redis being down never fails a caller: a failed GET is a miss that skips the SET,
/// a failed SET is ignored, a failed delete is dropped (the entry expires on its TTL).
/// </summary>
public sealed class ReadCache(IConnectionMultiplexer redis, ReadMetrics metrics)
{
    public static readonly TimeSpan Shared = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PerUser = TimeSpan.FromSeconds(60);

    /// <summary><c>RedisTimeoutException</c> (a connected but slow Redis) derives from <see cref="TimeoutException"/>, not <see cref="RedisException"/>.</summary>
    private static bool IsRedisFailure(Exception e) => e is RedisException or TimeoutException;

    /// <summary>Lower-hex SHA-256 of the request, the field of a per-request hash. Callers sort repeated fields first.</summary>
    public static string Field(IMessage request) => Convert.ToHexStringLower(SHA256.HashData(request.ToByteArray()));

    public Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load) where T : class, IMessage<T> =>
        GetOrLoadAsync(endpoint, key, parser, _ => ttl, load);

    /// <param name="ttl">Computed from the loaded value; a TTL of zero or less stores nothing.</param>
    public Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, Func<T, TimeSpan> ttl, Func<Task<T>> load) where T : class, IMessage<T> =>
        ReadThroughAsync(endpoint, db => db.StringGetAsync(key), parser, load, async (db, value) =>
        {
            var t = ttl(value);
            if (t > TimeSpan.Zero) await db.StringSetAsync(key, value.ToByteArray(), t);
        });

    /// <summary>One field of a hash that a single <see cref="Delete"/> drops; the hash TTL is set only when the hash is created.</summary>
    public Task<T> GetOrLoadFieldAsync<T>(string endpoint, string hash, string field, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load) where T : class, IMessage<T> =>
        ReadThroughAsync(endpoint, db => db.HashGetAsync(hash, field), parser, load, async (db, value) =>
        {
            await db.HashSetAsync(hash, field, value.ToByteArray());
            await db.KeyExpireAsync(hash, ttl, ExpireWhen.HasNoExpiry);
        });

    /// <summary>Fire-and-forget: never awaited, never logged, never throws.</summary>
    public void Delete(params RedisKey[] keys)
    {
        if (keys.Length == 0) return;
        try { redis.GetDatabase().KeyDelete(keys, CommandFlags.FireAndForget); }
        catch (Exception e) when (IsRedisFailure(e)) { }
    }

    /// <summary>Inside an explicit transaction use this; outside one call <see cref="Delete"/> right after the statement.</summary>
    public void DeleteAfterCommit(IAfterCommitContext context, params RedisKey[] keys) =>
        context.AfterCommit.Add(() => { Delete(keys); return Task.CompletedTask; });

    private async Task<T> ReadThroughAsync<T>(string endpoint, Func<IDatabase, Task<RedisValue>> get, MessageParser<T> parser,
        Func<Task<T>> load, Func<IDatabase, T, Task> store) where T : class, IMessage<T>
    {
        var start = Stopwatch.GetTimestamp();
        var db = redis.GetDatabase();
        var getFailed = false;
        try
        {
            var cached = await get(db);
            if (!cached.IsNull)
            {
                var hit = parser.ParseFrom((byte[])cached!);
                metrics.Record(endpoint, true, Stopwatch.GetElapsedTime(start).TotalSeconds);
                return hit;
            }
        }
        catch (Exception e) when (IsRedisFailure(e)) { getFailed = true; }

        var value = await load();
        if (!getFailed)
        {
            try { await store(db, value); }
            catch (Exception e) when (IsRedisFailure(e)) { }
        }
        metrics.Record(endpoint, false, Stopwatch.GetElapsedTime(start).TotalSeconds);
        return value;
    }
}

public static class ReadCacheExtensions
{
    /// <summary>The service registers its own <see cref="IConnectionMultiplexer"/> (<see cref="BloomRedis.Connect"/>).</summary>
    public static IServiceCollection AddBloomReadCache(this IServiceCollection services) =>
        services.AddSingleton<ReadMetrics>().AddSingleton<ReadCache>();
}
