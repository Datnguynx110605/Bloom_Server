using Bloom.Shared.Caching;
using Google.Protobuf;
using StackExchange.Redis;

namespace Bloom.Catalog.Caching;

/// <param name="Value">Null on a miss or a failed read.</param>
/// <param name="Failed">Redis failed (down, slow); the caller reads Postgres and skips the SET.</param>
public readonly record struct CacheRead<T>(T? Value, bool Failed) where T : class;

/// <summary>
/// Cache-aside store of 08-catalog §6.3 (plan R10). Redis being down never fails a caller: reads miss, writes are skipped,
/// invalidation is dropped (D9) and the entries expire by the 10 minute TTL, an upper bound (spread down to 90%, HLD-ADR-025).
/// </summary>
public sealed class CatalogCache(IConnectionMultiplexer redis, ReadCache reads)
{
    public const string CategoriesKey = "categories";
    public const string AdminProductsKey = "admin:products";
    public const string AdminReviewsKey = "admin:reviews";
    private const string VersionKey = "catalog:version";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    public static string ProductKey(Guid id) => $"product:{id}";

    public static string AdminProductKey(Guid id) => $"admin:product:{id}";

    public static string ReviewsKey(Guid productId) => $"reviews:{productId}";

    /// <summary>The per-user variant, which carries <c>my_review</c> (60 s TTL).</summary>
    public static string ReviewsCustomerKey(Guid productId) => $"reviews:{productId}:customer";

    /// <summary>Search keys carry the listings version, so a version bump retires every old page at once. Callers sort <c>option_value_ids</c> first.</summary>
    public static string SearchKey(long version, IMessage request) =>
        $"search:{version}:{ReadCache.Field(request)}";

    /// <summary>A failed read is a miss that must not be followed by a SET (plan R10): callers check <see cref="CacheRead{T}.Failed"/>.</summary>
    public async Task<CacheRead<T>> GetAsync<T>(string key, MessageParser<T> parser) where T : class, IMessage<T>
    {
        try
        {
            var value = await redis.GetDatabase().StringGetAsync(key);
            return new(value.IsNull ? null : parser.ParseFrom((byte[])value!), false);
        }
        catch (Exception e) when (ReadCache.IsRedisFailure(e)) { return new(null, true); }
    }

    public async Task SetAsync(string key, IMessage value)
    {
        try { await redis.GetDatabase().StringSetAsync(key, value.ToByteArray(), ReadCache.Spread(Ttl)); }
        catch (Exception e) when (ReadCache.IsRedisFailure(e)) { }
    }

    private readonly MissMerger _misses = new();

    /// <summary>
    /// One <paramref name="load"/> per pod for concurrent misses of <paramref name="identity"/> (spec Layer 2, HLD-ADR-025); the leader then runs
    /// <see cref="SetAsync"/> under <paramref name="storeKey"/>, none when it is null (a failed Redis read must not be followed by a SET, plan R10).
    /// A null result is returned to every caller and never stored, so NOT_FOUND stays uncached (08-catalog §6.3).
    /// </summary>
    public Task<T?> LoadOnceAsync<T>(string identity, MessageParser<T> parser, Func<Task<T?>> load, string? storeKey, CancellationToken ct)
        where T : class, IMessage<T> =>
        _misses.LoadAsync(identity, parser, load, storeKey is null ? null : value => SetAsync(storeKey, value), ct);

    /// <summary>Null when Redis fails: the caller reads Postgres and neither GETs nor SETs a search key (plan R10).</summary>
    public async Task<long?> CatalogVersionAsync()
    {
        try { return (long)await redis.GetDatabase().StringGetAsync(VersionKey); }
        catch (Exception e) when (ReadCache.IsRedisFailure(e)) { return null; }
    }

    /// <summary>Fire-and-forget: never awaited, never logged, never throws (D9).</summary>
    public void Invalidate(IReadOnlyCollection<Guid> products, bool categories, bool listings)
    {
        var keys = new List<RedisKey>();
        foreach (var p in products) keys.AddRange([ProductKey(p), AdminProductKey(p), ReviewsKey(p), ReviewsCustomerKey(p)]);
        if (products.Count > 0) keys.AddRange([AdminProductsKey, AdminReviewsKey]);
        if (categories) keys.Add(CategoriesKey);
        reads.Delete([.. keys]);
        if (!listings) return;
        try { redis.GetDatabase().StringIncrement(VersionKey, flags: CommandFlags.FireAndForget); }
        catch (Exception e) when (ReadCache.IsRedisFailure(e)) { }
    }
}
