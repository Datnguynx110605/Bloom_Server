namespace Bloom.Identity.Caching;

/// <summary>Redis keys of the cached read views (cache-aside rollout spec). Writers and readers must spell them the same way.</summary>
public static class CacheKeys
{
    public static string Me(Guid accountId) => $"me:{accountId:D}";

    public static string Addresses(Guid accountId) => $"addresses:{accountId:D}";

    public const string Staff = "staff";

    /// <summary>Hash: one field per <c>QueryAuditLog</c> request.</summary>
    public const string Audit = "audit";
}
