namespace Bloom.Notification.Caching;

public static class CacheKeys
{
    /// <summary>Hash: one field per <c>ListNotifications</c> request (page).</summary>
    public static string Notifications(Guid accountId) => $"notifications:{accountId:D}";

    public static string Unread(Guid accountId) => $"unread:{accountId:D}";
}
