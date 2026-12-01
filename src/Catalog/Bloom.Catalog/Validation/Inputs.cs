using System.Text.RegularExpressions;
using Bloom.Catalog.Errors;
using Bloom.Shared.Paging;

namespace Bloom.Catalog.Validation;

/// <summary>Input checks of plan R14, R19 and R20; each throws <c>VALIDATION_FAILED</c> naming the proto field.</summary>
public static partial class Inputs
{
    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z")] private static partial Regex SlugPattern();

    [GeneratedRegex(@"^[A-Z0-9][A-Z0-9-]{0,63}\z")] private static partial Regex SkuCodePattern();

    /// <summary>Length in Unicode scalar values, not UTF-16 units.</summary>
    private static int Scalars(string s) => s.EnumerateRunes().Count();

    /// <summary>Trimmed text of 1 to <paramref name="max"/> scalars.</summary>
    public static string Name(string raw, string field, int max)
    {
        var text = raw.Trim();
        if (Scalars(text) is 0 || Scalars(text) > max) throw CatalogErrors.Validation(field, $"{field} must be 1 to {max} characters.");
        return text;
    }

    public static string Slug(string raw) =>
        raw.Length <= 100 && SlugPattern().IsMatch(raw)
            ? raw
            : throw CatalogErrors.Validation("slug", "slug must be lowercase letters and digits separated by single hyphens, at most 100 characters.");

    public static string SkuCode(string raw) =>
        SkuCodePattern().IsMatch(raw)
            ? raw
            : throw CatalogErrors.Validation("code", "code must be 1 to 64 uppercase letters, digits or hyphens, not starting with a hyphen.");

    public static long PriceCents(long cents) =>
        cents > 0 ? cents : throw CatalogErrors.Validation("price_cents", "price_cents must be greater than 0.");

    /// <summary>Trimmed text of at most <paramref name="max"/> scalars; null or blank gives null.</summary>
    public static string? OptionalText(string? raw, string field, int max)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        return Scalars(text) <= max ? text : throw CatalogErrors.Validation(field, $"{field} must be at most {max} characters.");
    }

    /// <summary><paramref name="size"/> 0 is <paramref name="default"/>; at most <paramref name="max"/>.</summary>
    public static int PageSize(int size, int @default, int max) =>
        size < 0 || size > max ? throw CatalogErrors.Validation("page_size", $"page_size must be 1 to {max}.") : size == 0 ? @default : size;

    /// <summary>The last row's <c>(created_at or updated_at, id)</c> a <c>page_token</c> of the list <paramref name="tag"/> carries; null for the first page.</summary>
    public static (DateTimeOffset At, Guid Id)? After(string token, string tag)
    {
        if (token == "") return null;
        try { return PageToken.Decode<DateTimeOffset, Guid>(token, tag); }
        catch (InvalidPageTokenException) { throw CatalogErrors.Validation("page_token", PageToken.InvalidMessage); }
    }

    /// <summary>Until SearchProducts moves to tokens: <paramref name="page"/> 0 is page 1; <paramref name="size"/> 0 is <paramref name="default"/>. <c>Skip</c> is the row offset, clamped to <see cref="int.MaxValue"/>.</summary>
    public static (int Page, int Size, int Skip) Paging(int page, int size, int @default, int max)
    {
        if (page < 0) throw CatalogErrors.Validation("page", "page must be 1 or more.");
        if (size < 0 || size > max) throw CatalogErrors.Validation("page_size", $"page_size must be 1 to {max}.");
        var (p, s) = (page == 0 ? 1 : page, size == 0 ? @default : size);
        return (p, s, (int)Math.Min((long)(p - 1) * s, int.MaxValue));
    }
}
