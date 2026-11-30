namespace Bloom.Notification.Caching;

/// <summary>Redis keys of the cached read views (cache-aside rollout spec). Writers and readers must spell them the same way.</summary>
public static class CacheKeys
{
    /// <summary>Hash: one field per <c>ListNotifications</c> request (page).</summary>
    public static string Notifications(Guid accountId) => $"notifications:{accountId:D}";

    public static string Unread(Guid accountId) => $"unread:{accountId:D}";
}
