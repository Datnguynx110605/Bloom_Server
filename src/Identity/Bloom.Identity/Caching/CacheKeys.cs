namespace Bloom.Identity.Caching;

public static class CacheKeys
{
    public static string Me(Guid accountId) => $"me:{accountId:D}";

    public static string Addresses(Guid accountId) => $"addresses:{accountId:D}";

    public const string Staff = "staff";

    /// <summary>Hash: one field per <c>QueryAuditLog</c> request.</summary>
    public const string Audit = "audit";
}
