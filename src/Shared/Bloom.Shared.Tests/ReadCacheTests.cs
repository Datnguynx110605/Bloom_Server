using System.Diagnostics;
using System.Diagnostics.Metrics;
using Bloom.Shared.Caching;
using Bloom.Shared.Persistence;
using Bloom.Shared.Tests.Protos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Bloom.Shared.Tests;

public class ReadCacheTests(Containers containers) : IAsyncLifetime
{
    // Same exact tag as the Compose file (plan Task 11).
    private readonly RedisContainer _container = new RedisBuilder("redis:8.2.3").Build();
    private IConnectionMultiplexer _redis = null!;
    private ReadMetrics _metrics = null!;
    private ReadCache _cache = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _redis = BloomRedis.Connect(_container.GetConnectionString());
        _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        _metrics = new ReadMetrics(_services.GetRequiredService<IMeterFactory>(), new BloomOptions { ServiceName = "svc" });
        _cache = new ReadCache(_redis, _metrics);
    }

    public async ValueTask DisposeAsync()
    {
        await _redis.DisposeAsync();
        await _services.DisposeAsync();
        await _container.DisposeAsync();
    }

    private static ChargeResponse Charge(string id) => new() { ChargeId = id };

    private static string NewKey() => $"k:{Guid.NewGuid():N}";

    [Fact]
    public async Task Miss_loads_stores_with_ttl_then_hit_skips_load()
    {
        var key = NewKey();
        var loads = 0;
        Task<ChargeResponse> Load() { loads++; return Task.FromResult(Charge("c1")); }

        var first = await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.PerUser, Load, TestContext.Current.CancellationToken);
        var ttl = await _redis.GetDatabase().KeyTimeToLiveAsync(key);
        var second = await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.PerUser, Load, TestContext.Current.CancellationToken);

        Assert.Equal(1, loads);
        Assert.Equal(first, second);
        Assert.True(ttl > TimeSpan.Zero && ttl <= TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void Spread_stays_within_ninety_to_hundred_percent_and_varies()
    {
        var samples = Enumerable.Range(0, 1000).Select(_ => ReadCache.Spread(ReadCache.Shared)).ToList();
        Assert.All(samples, s => Assert.InRange(s, ReadCache.Shared * 0.9, ReadCache.Shared));
        Assert.True(samples.Distinct().Count() > 1);
    }

    [Fact]
    public async Task String_and_hash_ttls_are_spread_below_the_configured_ttl()
    {
        var db = _redis.GetDatabase();
        var strings = Enumerable.Range(0, 20).Select(_ => NewKey()).ToList();
        var hashes = Enumerable.Range(0, 20).Select(_ => NewKey()).ToList();
        foreach (var k in strings) await _cache.GetOrLoadAsync("e", k, ChargeResponse.Parser, ReadCache.Shared, () => Task.FromResult(Charge("c")), TestContext.Current.CancellationToken);
        foreach (var h in hashes) await _cache.GetOrLoadFieldAsync("e", h, "f", ChargeResponse.Parser, ReadCache.Shared, () => Task.FromResult(Charge("c")), TestContext.Current.CancellationToken);

        // The stores are fire-and-forget: wait for the last hash TTL before reading.
        await Poll.UntilAsync(async () => await db.KeyTimeToLiveAsync(hashes[^1]) is not null, 5, () => "the last hash TTL set");
        var stringTtls = new List<double>();
        foreach (var k in strings.Concat(hashes))
        {
            var ttl = (await db.KeyTimeToLiveAsync(k))!.Value;
            Assert.InRange(ttl, ReadCache.Shared * 0.9 - TimeSpan.FromSeconds(2), ReadCache.Shared);
            if (strings.Contains(k)) stringTtls.Add(Math.Round(ttl.TotalSeconds));
        }
        Assert.True(stringTtls.Distinct().Count() > 1);
    }

    [Fact]
    public async Task An_unreadable_cached_value_is_a_miss_that_is_overwritten()
    {
        var key = NewKey();
        var db = _redis.GetDatabase();
        await db.StringSetAsync(key, new byte[] { 0xFF, 0xFF, 0xFF });
        var loads = 0;
        Task<ChargeResponse> Load() { loads++; return Task.FromResult(Charge("c")); }
        using var capture = new MetricCapture();

        var value = await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken);

        Assert.Equal(Charge("c"), value);
        Assert.Equal(1, loads);
        Assert.Equal(1, capture.Count("svc_read_seconds", ("cache", "miss")));
        Assert.Equal(Charge("c"), ChargeResponse.Parser.ParseFrom((byte[])(await db.StringGetAsync(key))!));
    }

    [Fact]
    public async Task Hash_fields_share_one_delete()
    {
        var hash = NewKey();
        var loads = 0;
        Task<ChargeResponse> Load() { loads++; return Task.FromResult(Charge("c")); }
        Task Fill() => Task.WhenAll(
            _cache.GetOrLoadFieldAsync("e", hash, "a", ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken),
            _cache.GetOrLoadFieldAsync("e", hash, "b", ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken));

        await Fill();
        await Fill();
        Assert.Equal(2, loads);

        _cache.Delete(hash);
        await Poll.UntilAsync(async () => !await _redis.GetDatabase().KeyExistsAsync(hash), 5, () => "the hash deleted");
        await Fill();
        Assert.Equal(4, loads);
    }

    [Fact]
    public async Task Hash_ttl_is_set_once()
    {
        var hash = NewKey();
        var db = _redis.GetDatabase();
        await _cache.GetOrLoadFieldAsync("e", hash, "a", ChargeResponse.Parser, ReadCache.PerUser, () => Task.FromResult(Charge("a")), TestContext.Current.CancellationToken);
        await db.KeyExpireAsync(hash, TimeSpan.FromSeconds(5));
        await _cache.GetOrLoadFieldAsync("e", hash, "b", ChargeResponse.Parser, ReadCache.PerUser, () => Task.FromResult(Charge("b")), TestContext.Current.CancellationToken);

        Assert.True((await db.KeyTimeToLiveAsync(hash))!.Value <= TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Ttl_func_zero_or_negative_stores_nothing()
    {
        var key = NewKey();
        var value = await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, _ => TimeSpan.Zero, () => Task.FromResult(Charge("c")), TestContext.Current.CancellationToken);

        Assert.Equal(Charge("c"), value);
        Assert.False(await _redis.GetDatabase().KeyExistsAsync(key));
    }

    [Fact]
    public async Task Load_exception_propagates_and_stores_nothing()
    {
        var key = NewKey();
        using var capture = new MetricCapture();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _cache.GetOrLoadAsync<ChargeResponse>("e", key, ChargeResponse.Parser, ReadCache.Shared, () => throw new InvalidOperationException("boom"), TestContext.Current.CancellationToken));

        Assert.False(await _redis.GetDatabase().KeyExistsAsync(key));
        Assert.Equal(0, capture.Count("svc_read_seconds"));
    }

    /// <summary>A loader that counts its runs and blocks on a gate; <see cref="ReleaseAsync"/> waits for the first run, then 500 ms so every caller has passed its GET.</summary>
    private sealed class GatedLoad(Exception? fail = null)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _loads;

        public int Loads => _loads;

        public async Task<ChargeResponse> LoadAsync()
        {
            Interlocked.Increment(ref _loads);
            _started.TrySetResult();
            await _gate.Task;
            return fail is null ? Charge("c") : throw fail;
        }

        public async Task ReleaseAsync()
        {
            await _started.Task;
            await Task.Delay(500);
            _gate.SetResult();
        }
    }

    [Fact]
    public async Task Concurrent_misses_run_one_load()
    {
        var key = NewKey();
        var gated = new GatedLoad();
        using var capture = new MetricCapture();
        var calls = Enumerable.Range(0, 8).Select(_ => _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken)).ToList();

        await gated.ReleaseAsync();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, gated.Loads);
        Assert.All(results, r => Assert.Equal(Charge("c"), r));
        Assert.Equal(8, results.Distinct(ReferenceEqualityComparer.Instance).Count());
        await Poll.UntilAsync(async () => await _redis.GetDatabase().KeyExistsAsync(key), 5, () => "the key stored");
        Assert.Equal(8, capture.Count("svc_read_seconds", ("cache", "miss")));
    }

    [Fact]
    public async Task Redis_down_concurrent_misses_run_one_load()
    {
        await using var down = BloomRedis.Connect("127.0.0.1:1,connectTimeout=200");
        var cache = new ReadCache(down, _metrics);
        var gated = new GatedLoad();
        var calls = Enumerable.Range(0, 8).Select(_ => cache.GetOrLoadAsync("e", "k", ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken)).ToList();

        await gated.ReleaseAsync();
        await Task.WhenAll(calls);
        Assert.Equal(1, gated.Loads);

        await cache.GetOrLoadAsync("e", "k", ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken); // nothing stored, nothing left in flight
        Assert.Equal(2, gated.Loads);
    }

    [Fact]
    public async Task Different_fields_and_keys_load_separately()
    {
        var h = NewKey();
        var gated = new GatedLoad();
        var calls = new[]
        {
            _cache.GetOrLoadFieldAsync("e", h, "a", ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken),
            _cache.GetOrLoadFieldAsync("e", h, "b", ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken),
            _cache.GetOrLoadAsync("e", h, ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken),
        };

        await gated.ReleaseAsync();
        await Task.WhenAll(calls);

        Assert.Equal(3, gated.Loads);
    }

    [Fact]
    public async Task Concurrent_load_error_reaches_all_and_stores_nothing()
    {
        var key = NewKey();
        var gated = new GatedLoad(new InvalidOperationException("boom"));
        using var capture = new MetricCapture();
        var calls = Enumerable.Range(0, 4).Select(_ => _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.Shared, gated.LoadAsync, TestContext.Current.CancellationToken)).ToList();

        await gated.ReleaseAsync();

        foreach (var call in calls) await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.False(await _redis.GetDatabase().KeyExistsAsync(key));
        Assert.Equal(0, capture.Count("svc_read_seconds"));
    }

    [Fact]
    public async Task Redis_down_reads_through_and_delete_does_not_throw()
    {
        await using var down = BloomRedis.Connect("127.0.0.1:1,connectTimeout=200");
        var cache = new ReadCache(down, _metrics);
        var loads = 0;
        Task<ChargeResponse> Load() { loads++; return Task.FromResult(Charge("c")); }

        Assert.Equal(Charge("c"), await cache.GetOrLoadAsync("e", "k", ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken));
        Assert.Equal(Charge("c"), await cache.GetOrLoadAsync("e", "k", ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken));
        Assert.Equal(2, loads);

        var watch = Stopwatch.StartNew();
        cache.Delete("k");
        Assert.True(watch.ElapsedMilliseconds < 100);
    }

    [Fact]
    public async Task Hit_and_miss_are_recorded()
    {
        using var capture = new MetricCapture();
        var key = NewKey();
        Task<ChargeResponse> Load() => Task.FromResult(Charge("c"));
        await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken);
        await _cache.GetOrLoadAsync("e", key, ChargeResponse.Parser, ReadCache.Shared, Load, TestContext.Current.CancellationToken);

        Assert.Equal(1, capture.Count("svc_read_seconds", ("endpoint", "e"), ("cache", "miss")));
        Assert.Equal(1, capture.Count("svc_read_seconds", ("endpoint", "e"), ("cache", "hit")));
    }

    [Fact]
    public async Task Delete_after_commit_runs_on_commit_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = NewKey();
        var db = _redis.GetDatabase();
        await db.StringSetAsync(key, "v");
        var options = new DbContextOptionsBuilder<AfterCommitDbContext>()
            .UseNpgsql(await containers.CreateDatabaseAsync())
            .AddInterceptors(new AfterCommitInterceptor(NullLogger<AfterCommitInterceptor>.Instance))
            .Options;
        await using var context = new AfterCommitDbContext(options);

        await using (var tx = await context.Database.BeginTransactionAsync(ct))
        {
            _cache.DeleteAfterCommit(context, key);
            await tx.RollbackAsync(ct);
        }
        Assert.True(await db.KeyExistsAsync(key));

        await using (var tx = await context.Database.BeginTransactionAsync(ct))
        {
            _cache.DeleteAfterCommit(context, key);
            await tx.CommitAsync(ct);
        }
        await Poll.UntilAsync(async () => !await db.KeyExistsAsync(key), 5, () => "the key deleted after commit");
    }

    private sealed class AfterCommitDbContext(DbContextOptions<AfterCommitDbContext> options) : DbContext(options), IAfterCommitContext
    {
        public AfterCommitActions AfterCommit { get; } = new();
    }
}
