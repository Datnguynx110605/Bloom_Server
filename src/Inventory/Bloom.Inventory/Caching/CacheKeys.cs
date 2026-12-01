using StackExchange.Redis;

namespace Bloom.Inventory.Caching;

public static class CacheKeys
{
    /// <summary>The <c>GetSerial</c> view; <paramref name="serial"/> is normalized (<c>Inputs.Serial</c>).</summary>
    public static string Serial(string serial) => $"serial:{serial}";

    public static RedisKey[] Serials(IEnumerable<string> serials) => [.. serials.Select(s => (RedisKey)Serial(s))];
}
