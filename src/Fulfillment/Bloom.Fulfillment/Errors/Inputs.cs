using Bloom.Shared.Paging;

namespace Bloom.Fulfillment.Errors;

/// <summary>Request-field parsing for the gRPC services (plan R10): a bad value is <c>VALIDATION_FAILED</c> naming the proto field.</summary>
public static class Inputs
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;

    public static Guid Id(string value, string field) =>
        Guid.TryParseExact(value, "D", out var id) ? id : throw FulfillmentErrors.Validation(field, $"{field} must be a UUID.");

    /// <summary>Trimmed and upper-cased; 1 to 32 characters of <c>A-Z0-9</c>.</summary>
    public static string Serial(string value, string field)
    {
        var s = value.Trim().ToUpperInvariant();
        return s.Length is >= 1 and <= 32 && s.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            ? s
            : throw FulfillmentErrors.Validation(field, $"{field} must be 1-32 letters or digits.");
    }

    /// <summary><c>page_size</c> 0 is 50 and at most 100.</summary>
    public static int PageSize(int pageSize) =>
        pageSize is < 0 or > MaxPageSize ? throw FulfillmentErrors.Validation("page_size", $"The page size is 1 to {MaxPageSize}.") : pageSize == 0 ? DefaultPageSize : pageSize;

    /// <summary>The last row's <c>(created_at, id)</c> a <c>page_token</c> of the list <paramref name="tag"/> carries; null for the first page.</summary>
    public static (DateTimeOffset At, Guid Id)? After(string token, string tag)
    {
        if (token == "") return null;
        try { return PageToken.Decode<DateTimeOffset, Guid>(token, tag); }
        catch (InvalidPageTokenException) { throw FulfillmentErrors.Validation("page_token", PageToken.InvalidMessage); }
    }
}
