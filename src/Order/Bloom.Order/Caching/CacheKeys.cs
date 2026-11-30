using StackExchange.Redis;

namespace Bloom.Order.Caching;

/// <summary>Redis keys of the cached read views (cache-aside rollout spec). Writers and readers must spell them the same way.</summary>
public static class CacheKeys
{
    public static string Cart(Guid accountId) => $"cart:{accountId:D}";

    public static string CustomerOrder(Guid orderId) => $"order:{orderId:D}:customer";

    public static string StaffOrder(Guid orderId) => $"order:{orderId:D}:staff";

    /// <summary>Both views of one order; every writer of an order's columns, lines or history drops them together.</summary>
    public static RedisKey[] Order(Guid orderId) => [CustomerOrder(orderId), StaffOrder(orderId)];

    /// <summary>Hash: one field per page (<c>{page}:{size}</c>).</summary>
    public static string Orders(Guid accountId) => $"orders:{accountId:D}";

    public const string CheckoutSettings = "checkout-settings";
}
