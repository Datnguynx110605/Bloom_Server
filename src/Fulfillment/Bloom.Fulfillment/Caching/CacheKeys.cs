using StackExchange.Redis;

namespace Bloom.Fulfillment.Caching;

/// <summary>Redis keys of the cached read views (cache-aside rollout spec). Writers and readers must spell them the same way.</summary>
public static class CacheKeys
{
    /// <summary>Hash: one field per page (<c>{skip}:{take}</c>).</summary>
    public static string MyReturns(Guid accountId) => $"returns:{accountId:D}";

    /// <summary>Hash: one field per status filter and page (<c>{status}:{skip}:{take}</c>, empty status for none).</summary>
    public const string Returns = "returns";

    /// <summary>Hash: same field shape as <see cref="Returns"/>.</summary>
    public const string PackTasks = "pack-tasks";

    /// <summary>Hash: same field shape as <see cref="Returns"/>.</summary>
    public const string DeliveryFailures = "delivery-failures";

    public static string CustomerCoverage(string serial) => $"coverage:{serial}:customer";

    public static string StaffCoverage(string serial) => $"coverage:{serial}:staff";

    /// <summary>Both views of each serial's coverage; every writer of a coverage drops them together.</summary>
    public static RedisKey[] Coverage(IEnumerable<string> serials) =>
        [.. serials.SelectMany(s => new RedisKey[] { CustomerCoverage(s), StaffCoverage(s) })];
}
