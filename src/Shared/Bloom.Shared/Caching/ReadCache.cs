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
    private readonly Histogram<double> _read = meterFactory.Create(BloomMetrics.MeterName).CreateHistogram<double>($"{options.ServiceName}_read_seconds", "s",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5] });

    public void Record(string endpoint, bool hit, double seconds) =>
        _read.Record(seconds, new("endpoint", endpoint), new("cache", hit ? "hit" : "miss"));
}

public static class BloomRedis
{
    public static IConnectionMultiplexer Connect(string configuration)
    {
        var redis = ConfigurationOptions.Parse(configuration);
        redis.AbortOnConnectFail = false; // start and serve while Redis is down (spec Global Constraints: Redis options)
        redis.ConnectTimeout = 1000;
        redis.AsyncTimeout = 1000;
        redis.SyncTimeout = 1000; // commands queued while disconnected time out by this one, not AsyncTimeout
        return ConnectionMultiplexer.Connect(redis);
    }
}

/// <summary>
/// Cache-aside reads over Redis. Redis being down never fails a caller: a failed GET is a miss that skips the SET,
/// a failed SET is ignored, a failed delete is dropped (the entry expires on its TTL). Concurrent misses of one identity are merged
/// per pod into one load (HLD-ADR-025).
/// </summary>
public sealed class ReadCache(IConnectionMultiplexer redis, ReadMetrics metrics)
{
    private readonly MissMerger _merger = new(); // ReadCache is a singleton, so this is per pod (spec Layer 2, HLD-ADR-025)

    public static readonly TimeSpan Shared = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PerUser = TimeSpan.FromSeconds(60);

    /// <summary>Random 90-100% of <paramref name="ttl"/>, so entries filled together do not expire together (HLD-ADR-025 S1, HLD-ADR-023). Downward only: the configured TTL stays the staleness bound.</summary>
    public static TimeSpan Spread(TimeSpan ttl) => ttl * (0.9 + 0.1 * Random.Shared.NextDouble());

    /// <summary><c>RedisTimeoutException</c> (a connected but slow Redis) derives from <see cref="TimeoutException"/>, not <see cref="RedisException"/>.</summary>
    public static bool IsRedisFailure(Exception e) => e is RedisException or TimeoutException;

    /// <summary>Lower-hex SHA-256 of the request, the field of a per-request hash. Callers sort repeated fields first.</summary>
    public static string Field(IMessage request) => Convert.ToHexStringLower(SHA256.HashData(request.ToByteArray()));

    /// <param name="ct">Bounds only this caller's wait as a waiter on another caller's load; it cancels neither the Redis GET nor the load.</param>
    public Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load, CancellationToken ct = default) where T : class, IMessage<T> =>
        GetOrLoadAsync(endpoint, key, parser, _ => ttl, load, ct);

    /// <param name="ct">Bounds only this caller's wait as a waiter on another caller's load; it cancels neither the Redis GET nor the load.</param>
    /// <param name="ttl">Computed from the loaded value; a TTL of zero or less stores nothing. The store is fire-and-forget.</param>
    public Task<T> GetOrLoadAsync<T>(string endpoint, string key, MessageParser<T> parser, Func<T, TimeSpan> ttl, Func<Task<T>> load, CancellationToken ct = default) where T : class, IMessage<T> =>
        ReadThroughAsync(endpoint, key, db => db.StringGetAsync(key), parser, load, (db, value) =>
        {
            var t = ttl(value);
            if (t > TimeSpan.Zero) db.StringSet(key, value.ToByteArray(), Spread(t), flags: CommandFlags.FireAndForget);
        }, ct);

    /// <summary>One field of a hash that a single <see cref="Delete"/> drops; the hash TTL is set only when the hash is created.</summary>
    /// <param name="ct">Bounds only this caller's wait as a waiter on another caller's load; it cancels neither the Redis GET nor the load.</param>
    public Task<T> GetOrLoadFieldAsync<T>(string endpoint, string hash, string field, MessageParser<T> parser, TimeSpan ttl, Func<Task<T>> load, CancellationToken ct = default) where T : class, IMessage<T> =>
        ReadThroughAsync(endpoint, $"{hash}\0{field}", db => db.HashGetAsync(hash, field), parser, load, (db, value) =>
        {
            db.HashSet(hash, field, value.ToByteArray(), flags: CommandFlags.FireAndForget);
            db.KeyExpire(hash, Spread(ttl), ExpireWhen.HasNoExpiry, CommandFlags.FireAndForget);
        }, ct);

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

    /// <param name="identity">What concurrent misses are merged by (spec Layer 2): the key, or hash and field joined by a NUL, so a string key never collides with a hash field.</param>
    private async Task<T> ReadThroughAsync<T>(string endpoint, string identity, Func<IDatabase, Task<RedisValue>> get, MessageParser<T> parser,
        Func<Task<T>> load, Action<IDatabase, T> store, CancellationToken ct) where T : class, IMessage<T>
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
        catch (InvalidProtocolBufferException) { } // unreadable entry: a miss, the store below overwrites it

        // The merger does not guard the store (spec Layer 2, HLD-ADR-025), so the Redis-failure catch stays inside it: Redis failing is a miss, never a failed request.
        Func<T, Task>? merged = getFailed ? null : loaded =>
        {
            try { store(db, loaded); }
            catch (Exception e) when (IsRedisFailure(e)) { }
            return Task.CompletedTask;
        };
        var value = (await _merger.LoadAsync(identity, parser, async () => (T?)await load(), merged, ct))!;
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
