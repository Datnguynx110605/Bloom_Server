using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>What a customer sees and the staff do around a regular order (HLD §8.2, §8.3), through the gateway, for the purchase, payment and cancellation flow tests.</summary>
internal static class PurchaseFlow
{
    /// <summary>LLD 03 §6.3 step 6: <c>round_half_up(net × rate / 10000)</c>.</summary>
    public static long Tax(long net, long rateBp) => (net * rateBp + 5_000) / 10_000;

    /// <summary>The first notification of the customer of this type (and whose body has <paramref name="bodyContains"/>), once the consumer has made it.</summary>
    public static async Task<JsonElement> NotificationAsync(Customer customer, string type, string? bodyContains = null)
    {
        var found = await Poll.UntilAsync(
            async () => Items(await customer.Http.GetJsonAsync("/api/notifications"), "notifications")
                .Where(n => Text(n, "type") == type && (bodyContains is null || Text(n, "body").Contains(bodyContains, StringComparison.Ordinal)))
                .Cast<JsonElement?>().FirstOrDefault(),
            n => n is not null,
            $"customer {customer.Id} to have a {type} notification{(bodyContains is null ? "" : $" saying '{bodyContains}'")}");
        return found!.Value;
    }

    /// <summary>The newest email to the customer whose subject has <paramref name="subject"/> and whose text has <paramref name="textContains"/> (two emails can share a subject: an expiry and a late payment).</summary>
    public static Task<MailpitMessage> MailAsync(Customer customer, string subject, string? textContains = null) =>
        Poll.UntilAsync(
            () => Mailpit.WaitForAsync(customer.Email, subject),
            m => textContains is null || m.Text.Contains(textContains, StringComparison.Ordinal),
            $"an email '{subject}' to {customer.Email}{(textContains is null ? "" : $" saying '{textContains}'")}");

    /// <summary>The staff payment view of the order (LLD 04 §5.1 GetPayment).</summary>
    public static Task<JsonElement> PaymentViewAsync(Staff admin, string orderId) => admin.Http.GetJsonAsync($"/api/admin/payments/{orderId}");

    /// <summary>The payment view once a refund has succeeded (the refund command is asynchronous, LLD 04 §6.3: executor every 5 s).</summary>
    public static Task<JsonElement> RefundedAsync(Staff admin, string orderId) =>
        Poll.UntilAsync(() => PaymentViewAsync(admin, orderId), v => Items(v, "refunds").Any(r => Text(r, "status") == "succeeded"), $"the refund of order {orderId} to succeed", TimeSpan.FromSeconds(60));

    /// <summary>The stock row of the SKU once its <c>available</c> count is <paramref name="available"/> (reservations and releases are messages and commands).</summary>
    public static async Task<JsonElement> AvailableAsync(Guid skuId, long available)
    {
        var warehouse = await Users.StaffAsync("warehouse");
        var stock = await Poll.UntilAsync(() => LaunchFlow.StockAsync(warehouse, skuId), s => s is { } row && Cents(row, "available") == available, $"SKU {skuId} to have {available} available");
        return stock!.Value;
    }

    /// <summary>The customer cancels the order at its current version.</summary>
    public static async Task<JsonElement> CancelAsync(Customer customer, string orderId) =>
        await customer.Http.PostJsonAsync($"/api/orders/{orderId}/cancel", new { version = (await GetOrderAsync(customer, orderId)).GetProperty("version") });

    /// <summary>The raw refusal of a customer's cancel, for a test that expects one.</summary>
    public static async Task<HttpResponseMessage> TryCancelAsync(Customer customer, string orderId) =>
        await customer.Http.SendAsync(HttpMethod.Post, $"/api/orders/{orderId}/cancel", new { version = (await GetOrderAsync(customer, orderId)).GetProperty("version") });

    /// <summary>Support cancels the order on the customer's behalf at its current version (ORD-R14).</summary>
    public static async Task<HttpResponseMessage> TrySupportCancelAsync(Staff support, Customer customer, string orderId, string reason) =>
        await support.Http.SendAsync(HttpMethod.Post, $"/api/admin/orders/{orderId}/cancel", new { reason, version = (await GetOrderAsync(customer, orderId)).GetProperty("version") });

    /// <summary>The <c>reason</c> of a bloom error response of the given status.</summary>
    public static async Task<string> ReasonAsync(HttpResponseMessage response, int status)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True((int)response.StatusCode == status, $"Expected {status}, got {(int)response.StatusCode}: {body}");
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("details")[0].GetProperty("reason").GetString()!;
        }
    }

    /// <summary>Moves the checkout deadline of a pending order into the past, so the expiry sweep (every 10 s, LLD 03 §6.9) cancels it without waiting 15 minutes (CHK-R05).</summary>
    public static Task BackdateDeadlineAsync(string orderId) =>
        Db.BackdateAsync("bloom_order", "UPDATE orders SET deadline_at = now() - interval '1 minute' WHERE id = $1 AND status = 'pending_payment'", Guid.Parse(orderId));
}
