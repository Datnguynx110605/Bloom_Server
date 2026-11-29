using Bloom.E2E.Tests.Api;
using static Bloom.E2E.Tests.Api.FulfillmentFlow;
using static Bloom.E2E.Tests.Flows.PurchaseFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// Cancellation of a paid order (HLD §8.3; LLD 03 §6.6; LLD 05 §6.1; product rules ORD-R05 to R07, R14, CHK-R16). A customer may cancel until packing starts and Support until the carrier picks the parcel up;
/// either gets a full refund, the stock back, the coupon use back and an email. Every test that cancels a paid order first waits for its pack task, because of the owner item below.
///
/// Owner item (LLD 05 §6.1, F-02): Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read. Waiting for the pack task keeps these tests deterministic.
/// </summary>
public sealed class CancellationFlowTests
{
    [Fact]
    public async Task CustomerCancelsBeforePackingAndGetsTheRefundTheStockAndTheCouponBack() // HLD §8.3, ORD-R05, R06, CHK-R16, PRM-R10, LLD 03 §6.6, LLD 04 §6.3, O-12, PR-04
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (ann, bea) = (await LaunchFlow.BuyerAsync(), await LaunchFlow.BuyerAsync());
        var (_, sku) = await Shop.ProductAsync(admin, stock: 3);
        var code = Text(await CouponAsync(admin, totalLimit: 1), "code");
        await SetLineAsync(ann, sku, 2);
        var paid = await PayAsync(ann, await CheckoutAsync(ann, coupon: code));
        var (orderId, number, total) = (Text(paid, "id"), Text(paid, "number"), Cents(paid, "totalCents"));
        await WaitForPackTaskAsync(orderId);
        await AvailableAsync(sku, 1);

        // While the coupon's one use belongs to Ann's paid order, nobody else gets it.
        await SetLineAsync(bea, sku, 1);
        await (await CheckoutRawAsync(bea, coupon: code)).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");

        // Ann cancels: the order is Cancelled by the customer, on record with her as the actor (ORD-R04).
        var cancelled = await CancelAsync(ann, orderId);
        Assert.Equal("cancelled", Text(cancelled, "status"));
        Assert.Equal("customer", Text(cancelled, "cancelReason"));
        var last = Items(cancelled, "history")[^1];
        Assert.Equal(["paid", "cancelled", "customer"], new[] { Text(last, "fromStatus"), Text(last, "toStatus"), Text(last, "actorType") });

        // The coupon use is restored with the cancel, so Bea can have it now (PRM-R10).
        Assert.True(Cents(await CheckoutAsync(bea, coupon: code), "discountCents") > 0);

        // The full total goes back to the original payment, the units are available again, and the warehouse no longer has the task to pack.
        var view = await RefundedAsync(admin, orderId);
        Assert.Equal(total, Cents(Assert.Single(Items(view, "refunds")), "amountCents"));
        Assert.Equal(total, Cents(view.GetProperty("payment"), "refundedCents"));
        await AvailableAsync(sku, 2); // Bea's pending order holds one of the three
        Assert.Equal("cancelled", Text(await PackTaskAsync(orderId, "cancelled"), "status"));

        // She is told by email and in the app, twice: the cancellation and the refund.
        await MailAsync(ann, $"Order {number} was cancelled", "As you asked");
        await NotificationAsync(ann, "order.cancelled", "As you asked");
        await MailAsync(ann, $"Your refund for order {number}");
        await NotificationAsync(ann, "refund.issued");
    }

    [Fact]
    public async Task SupportCancelsAPackedOrderBeforePickupAndTheLabelWarrantyAndStockAreReleased() // HLD §8.3, ORD-R14, ORD-R06, INV-R19, LLD 03 §6.6, LLD 05 §6.1 (CancelPackTask: packed), O-14, F-02
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var ann = await LaunchFlow.BuyerAsync();
        var (productId, skuId, serials) = await SerializedProductAsync(admin, 2);
        var plan = await PlanSkuAsync(admin, productId);
        var (orderId, task) = await PaidAsync(ann, skuId, 1, plan); // waits for the pack task
        var paid = await GetOrderAsync(ann, orderId);
        var (packed, shipment) = await PackAsync(warehouse, task, [serials[0]]);
        Assert.Equal("packed", Text(packed, "status"));
        await Poll.UntilAsync(() => Fakes.LabelAsync(Guid.Parse(Id(shipment))), l => l is not null, "fulfillment to buy the label");
        await WaitForStatusAsync(ann, orderId, "packing");
        Assert.Equal("pending_delivery", Text(await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}"), "status"));
        await AvailableAsync(skuId, 1);

        // The warehouse has packed it and the label is bought, but the carrier has not taken it: Support can still cancel for the customer.
        var cancelled = await Client.JsonAsync(await TrySupportCancelAsync(support, ann, orderId, "Customer called: wrong address " + Users.UniqueSuffix()));
        Assert.Equal("cancelled", Text(cancelled, "status"));
        Assert.Equal("support", Text(cancelled, "cancelReason"));

        // Full refund (the plan included), the label voided, the serial back in stock, the plan's coverage ended, the pack task cancelled.
        var view = await RefundedAsync(admin, orderId);
        Assert.Equal(Cents(paid, "totalCents"), Cents(Assert.Single(Items(view, "refunds")), "amountCents"));
        await Poll.UntilAsync(() => Fakes.LabelAsync(Guid.Parse(Id(shipment))), l => l is { Voided: true }, "the label to be voided at Shippo");
        await AvailableAsync(skuId, 2);
        await Poll.UntilAsync(async () => Text(await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}"), "status"), s => s == "cancelled", "the plan's coverage to be cancelled");
        Assert.Equal("cancelled", Text(await PackTaskAsync(orderId, "cancelled"), "status"));

        // The customer is told it was Support who cancelled.
        await MailAsync(ann, $"Order {Text(paid, "number")} was cancelled", "support team");
        await MailAsync(ann, $"Your refund for order {Text(paid, "number")}");
    }

    [Fact]
    public async Task CustomerCannotCancelOnceTheWarehouseStartedPacking() // ORD-R07, ORD-R05, LLD 03 §6.6 (customer: only if fulfillment has not started packing), §5.4 CANCEL_NOT_ALLOWED (PACKING_STARTED maps to it), O-13, F-02
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var ann = await LaunchFlow.BuyerAsync();
        var (_, skuId, serials) = await SerializedProductAsync(admin, 1);
        var (orderId, task) = await PaidAsync(ann, skuId, 1); // waits for the pack task

        // Packing starts. The order may still say Paid for a moment (the message is on its way): fulfillment answers PACKING_STARTED, and the customer is refused either way.
        var started = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{Id(task)}/start", new { version = task.GetProperty("version") });
        Assert.Equal("CANCEL_NOT_ALLOWED", await ReasonAsync(await TryCancelAsync(ann, orderId), 400));
        await WaitForStatusAsync(ann, orderId, "packing");
        Assert.Equal("CANCEL_NOT_ALLOWED", await ReasonAsync(await TryCancelAsync(ann, orderId), 400));

        // Still refused once packed; nothing was refunded and the stock is still the customer's.
        await warehouse.Http.PostJsonAsync($"{Route}/tasks/{Id(task)}/serials", new { lineNo = 1, serial = serials[0] });
        await warehouse.Http.PostJsonAsync($"{Route}/tasks/{Id(task)}/complete", new { version = started.GetProperty("version") });
        Assert.Equal("CANCEL_NOT_ALLOWED", await ReasonAsync(await TryCancelAsync(ann, orderId), 400));
        Assert.Equal("packing", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));
        await AvailableAsync(skuId, 0);
    }

    [Fact]
    public async Task NeitherCustomerNorSupportCanCancelAfterTheCarrierHasTheParcel() // ORD-R14 (until carrier pickup), ORD-R07, LLD 03 §6.6, §5.4 ALREADY_SHIPPED, CANCEL_NOT_ALLOWED, O-15
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var ann = await LaunchFlow.BuyerAsync();
        var (_, skuId, serials) = await SerializedProductAsync(admin, 1);
        var (orderId, task) = await PaidAsync(ann, skuId, 1);
        var (_, shipment) = await PackAsync(warehouse, task, [serials[0]]);
        await HandOverAsync(warehouse, Id(shipment));

        // Right after the handover the order may not know yet: fulfillment refuses (ALREADY_SHIPPED) or the order's own status does (CANCEL_NOT_ALLOWED). Support is refused either way.
        Assert.Contains(await ReasonAsync(await TrySupportCancelAsync(support, ann, orderId, "too late"), 400), new[] { "ALREADY_SHIPPED", "CANCEL_NOT_ALLOWED" });
        await WaitForStatusAsync(ann, orderId, "shipped");

        // Shipped: no cancel for the customer (their route is a return once delivered, ORD-R07), none for Support, and no refund.
        Assert.Equal("CANCEL_NOT_ALLOWED", await ReasonAsync(await TryCancelAsync(ann, orderId), 400));
        Assert.Equal("CANCEL_NOT_ALLOWED", await ReasonAsync(await TrySupportCancelAsync(support, ann, orderId, "too late"), 400));
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));
    }
}
