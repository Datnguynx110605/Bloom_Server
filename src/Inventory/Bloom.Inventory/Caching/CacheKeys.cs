using StackExchange.Redis;

namespace Bloom.Inventory.Caching;

/// <summary>Redis keys of the cached read views (cache-aside rollout spec). Writers and readers must spell them the same way.</summary>
public static class CacheKeys
{
    /// <summary>The <c>GetSerial</c> view; <paramref name="serial"/> is normalized (<c>Inputs.Serial</c>).</summary>
    public static string Serial(string serial) => $"serial:{serial}";

    public static RedisKey[] Serials(IEnumerable<string> serials) => [.. serials.Select(s => (RedisKey)Serial(s))];
}
