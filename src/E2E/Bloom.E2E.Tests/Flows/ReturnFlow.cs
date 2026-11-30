using System.Text.Json;
using Bloom.E2E.Tests.Api;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>Return, inspection, decision and delivery-failure steps of HLD §8.4 and LLD 05 §6.4, §6.5 as the customer, the warehouse and Support take them, and the money rules the tests expect (RET-R06, R13, R14, FR-02).</summary>
internal static class ReturnFlow
{
    /// <summary>Cents as the refund email writes them: <c>123456</c> is <c>$1,234.56</c>.</summary>
    public static string Dollars(long cents) => FormattableString.Invariant($"${cents / 100:N0}.{cents % 100:00}");

    /// <summary>LLD 05 §6.4.1 step 1 (FR-02): the share of one unit of a line, the last unit of the line taking the remainder.</summary>
    public static long Share(long paidCents, int quantity, bool last) => last ? paidCents - (quantity - 1) * (paidCents / quantity) : paidCents / quantity;

    /// <summary>LLD 05 §6.4.1 step 2 (RET-R14): the tax part of a partial refund, <c>round_half_up(partial × unit_tax / share)</c>.</summary>
    public static long TaxPart(long partialCents, long unitTaxCents, long shareCents) => (2 * partialCents * unitTaxCents + shareCents) / (2 * shareCents);

    /// <summary>The tracking number of a return label. The Shippo fake numbers a transaction and its tracking alike (<c>https://labels.test/7.pdf</c> and <c>TRK7</c>), and the return API does not show the number.</summary>
    public static string ReturnTracking(string labelUrl) => "TRK" + Path.GetFileNameWithoutExtension(new Uri(labelUrl).AbsolutePath);

    public static Task<HttpResponseMessage> TryRequestAsync(Customer customer, string orderId, int lineNo = 1, int quantity = 1) =>
        customer.Http.SendAsync(HttpMethod.Post, "/api/returns", new { orderId = Guid.Parse(orderId), units = new[] { new { lineNo, quantity } } }, Guid.NewGuid());

    public static async Task<JsonElement> RequestAsync(Customer customer, string orderId, int lineNo = 1, int quantity = 1) =>
        await Client.JsonAsync(await TryRequestAsync(customer, orderId, lineNo, quantity));

    /// <summary>The return as the customer lists it once it has <paramref name="status"/> (LLD 05 §4.3).</summary>
    public static async Task<JsonElement> ReturnAsync(Customer customer, string returnId, string status) =>
        await Poll.UntilAsync(
            async () => Items(await customer.Http.GetJsonAsync("/api/returns")).Single(r => Id(r) == returnId),
            r => Text(r, "status") == status,
            $"return {returnId} to be {status} for its customer");

    /// <summary>The carrier scans the return label (<c>TRANSIT</c>): the customer's return is in transit (LLD 05 §6.3).</summary>
    public static async Task<JsonElement> InTransitAsync(Customer customer, JsonElement labelled)
    {
        await Fakes.TrackAsync(ReturnTracking(Text(labelled, "labelUrl")), "TRANSIT");
        return await ReturnAsync(customer, Id(labelled), "in_transit");
    }

    /// <summary>The warehouse receives the parcel (LLD 05 §6.4 ReceiveReturn).</summary>
    public static Task<JsonElement> ReceiveAsync(Staff warehouse, string returnId) => warehouse.Http.PostJsonAsync($"{FulfillmentFlow.Route}/returns/{returnId}/receive", new { });

    /// <summary>The warehouse records the serials of the units that came back (unit 1, 2, ...) with the same <paramref name="result"/> each (RET-R04).</summary>
    public static Task<JsonElement> InspectAsync(Staff warehouse, string returnId, string[] serials, string result = "ok") =>
        warehouse.Http.PostJsonAsync(
            $"{FulfillmentFlow.Route}/returns/{returnId}/inspection",
            new { units = serials.Select((serial, i) => new { unitNo = i + 1, receivedSerial = serial, result, notes = "" }).ToArray() });

    /// <summary>Support decides every unit of the return.</summary>
    public static Task<JsonElement> DecideAsync(Staff support, string returnId, params (string Decision, long PartialCents)[] units) =>
        support.Http.PostJsonAsync(
            $"{FulfillmentFlow.Route}/returns/{returnId}/decision",
            new { units = units.Select((u, i) => new { unitNo = i + 1, decision = u.Decision, partialCents = u.PartialCents }).ToArray() },
            Guid.NewGuid());

    /// <summary>One unit of line 1 from the request to the decision, with only the states checked that a later step needs. Returns the decision.</summary>
    public static async Task<JsonElement> OneUnitReturnAsync(Customer customer, Staff warehouse, Staff support, string orderId, string serial, string decision = "full", long partialCents = 0)
    {
        var requested = await RequestAsync(customer, orderId);
        await InTransitAsync(customer, await ReturnAsync(customer, Id(requested), "label_issued"));
        await ReceiveAsync(warehouse, Id(requested));
        await InspectAsync(warehouse, Id(requested), [serial]);
        return await DecideAsync(support, Id(requested), (decision, partialCents));
    }

    /// <summary>The delivery failure of the shipment as Support lists it with <paramref name="status"/> (the carrier's webhook has been answered, so the flag is already there).</summary>
    public static async Task<JsonElement> FailureAsync(Staff support, string shipmentId, string status) =>
        (await Poll.UntilAsync(
            async () => Items(await support.Http.GetJsonAsync($"{FulfillmentFlow.Route}/failures?status={status}&pageSize=100")).Where(f => Text(f, "shipmentId") == shipmentId).Cast<JsonElement?>().FirstOrDefault(),
            f => f is not null,
            $"Support to list a {status} delivery failure of shipment {shipmentId}"))!.Value;

    /// <summary>The stock row of the SKU once <paramref name="done"/> is true of it (the commands of fulfillment reach inventory by message).</summary>
    public static async Task<JsonElement> StockUntilAsync(Guid skuId, Func<JsonElement, bool> done, string what)
    {
        var warehouse = await Users.StaffAsync("warehouse");
        var stock = await Poll.UntilAsync(() => LaunchFlow.StockAsync(warehouse, skuId), s => s is { } row && done(row), $"SKU {skuId} to have {what}");
        return stock!.Value;
    }

    /// <summary>The refund of the order once it has succeeded: it must be the only one, of exactly <paramref name="cents"/>, and the payment must show the same total refunded.</summary>
    public static async Task AssertSingleRefundAsync(Staff admin, string orderId, long cents)
    {
        var view = await PurchaseFlow.RefundedAsync(admin, orderId);
        Assert.Equal(cents, Cents(Assert.Single(Items(view, "refunds")), "amountCents"));
        Assert.Equal(cents, Cents(view.GetProperty("payment"), "refundedCents"));
    }

    /// <summary>The line of an order by its number.</summary>
    public static JsonElement Line(JsonElement order, int lineNo) => Items(order, "lines").Single(l => l.GetProperty("lineNo").GetInt32() == lineNo);

    /// <summary>The types of the customer's in-app notifications.</summary>
    public static async Task<string[]> NotificationTypesAsync(Customer customer) =>
        Items(await customer.Http.GetJsonAsync("/api/notifications"), "notifications").Select(n => Text(n, "type")).ToArray();
}
