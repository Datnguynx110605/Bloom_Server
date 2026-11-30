using static Bloom.E2E.Tests.Flows.LaunchFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// Pre-orders waiting for goods (HLD §8.5; LLD 02 §6.3, §6.4, §6.5; LLD 03 §6.5, §6.6; INV-R10, INV-R11, LCH-R19 to R21). The launch has no stock when the customers pay, as when the goods
/// have not arrived: the warehouse receives them afterwards, and the staff move the release date to just ahead, because waiting a day is not possible.
/// </summary>
public sealed class PreorderFlowTests
{
    [Fact]
    public async Task ArrivingGoodsFillTheOldestPreorderFirstAndTheOrderShipsOnceTheLaunchIsReleased() // HLD §8.5, INV-R10, R11, LCH-R19, R20, LLD 02 §6.4 (strict FIFO), I-04, LLD 03 §6.5, LLD 09 §5.3
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (ann, bea) = (await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 1, stock: 0);
        await JoinAsync(ann, id);
        await JoinAsync(bea, id);
        var (annPass, beaPass) = (await AdmittedAsync(ann, id), await AdmittedAsync(bea, id));
        await StorefrontOpenAsync(productId);

        // Ann pays first, Bea after her: Ann is the oldest backorder (INV-R10 orders by payment time).
        var annCheckout = await CheckoutAsync(annPass, id, skuId);
        var annOrderId = Text(annCheckout, "orderId");
        await PayPreorderAsync(ann, annCheckout);
        var beaCheckout = await CheckoutAsync(beaPass, id, skuId);
        var beaOrderId = Text(beaCheckout, "orderId");
        await PayPreorderAsync(bea, beaCheckout);
        await WaitForCountsAsync(admin, id, skuId, held: 0, sold: 2);

        // One unit arrives for two waiting pre-orders: it goes to Ann, and Bea keeps waiting (strict FIFO, INV-R11). Regular buyers see none of it.
        await ReceiveAsync(warehouse, skuId, 1);
        var level = await Poll.UntilAsync(() => StockAsync(warehouse, skuId), s => s is { } stock && Cents(stock, "committed") == 1 && Cents(stock, "backordered") == 1, "the unit to be allocated to the oldest pre-order");
        Assert.Equal(0, Cents(level!.Value, "onHand"));
        Assert.Equal(0, Cents(level.Value, "available"));
        Assert.Equal("awaiting_stock", Text(await GetOrderAsync(ann, annOrderId), "status")); // LCH-R19: the stock is hers, but the launch is not released

        // At the release date Ann's order is paid and ready to fulfil: fulfillment lists its pack task. Bea's is still waiting, and she is told of the delay.
        await ReleaseSoonAsync(admin, id);
        var annPaid = await WaitForStatusAsync(ann, annOrderId, "paid");
        Assert.Equal(["awaiting_stock", "paid"], new[] { Text(Items(annPaid, "history")[^1], "fromStatus"), Text(Items(annPaid, "history")[^1], "toStatus") });
        await PackTaskAsync(annOrderId);
        await Mailpit.WaitForAsync(bea.Email, $"Your pre-order {Text(beaCheckout, "number")} is delayed");
        Assert.Equal("awaiting_stock", Text(await GetOrderAsync(bea, beaOrderId), "status"));

        // The next receipt fills Bea's pre-order, and since the launch is already released it is paid at once.
        await ReceiveAsync(warehouse, skuId, 1);
        await WaitForStatusAsync(bea, beaOrderId, "paid");
        await PackTaskAsync(beaOrderId);
        level = await StockAsync(warehouse, skuId);
        Assert.Equal(2, Cents(level!.Value, "committed"));
        Assert.Equal(0, Cents(level.Value, "backordered"));
    }

    [Fact]
    public async Task AWaitingPreorderCancelledBeforeTheGoodsArriveLosesItsBackorderAndGetsNoUnit() // LCH-R16, R21, ORD-R05, ORD-R06, INV-R10, LLD 02 §6.5 (backordered: no counters), LLD 03 §6.6, HLD §8.5 step 4
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (ann, bea) = (await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 1, stock: 0);
        await JoinAsync(ann, id);
        await JoinAsync(bea, id);
        var (annPass, beaPass) = (await AdmittedAsync(ann, id), await AdmittedAsync(bea, id));
        await StorefrontOpenAsync(productId);
        var annCheckout = await CheckoutAsync(annPass, id, skuId);
        var annOrderId = Text(annCheckout, "orderId");
        var annPaid = await PayPreorderAsync(ann, annCheckout);
        var beaCheckout = await CheckoutAsync(beaPass, id, skuId);
        var beaOrderId = Text(beaCheckout, "orderId");
        await PayPreorderAsync(bea, beaCheckout);
        await WaitForCountsAsync(admin, id, skuId, held: 0, sold: 2);

        // Ann, the oldest, cancels while waiting. A pre-order has no pack task yet, so nothing races with it.
        var cancelled = await ann.Http.PostJsonAsync($"/api/orders/{annOrderId}/cancel", new { version = annPaid.GetProperty("version") });
        Assert.Equal("cancelled", Text(cancelled, "status"));
        Assert.Equal("customer", Text(cancelled, "cancelReason"));
        await Mailpit.WaitForAsync(ann.Email, $"Order {Text(annCheckout, "number")} was cancelled");

        // Her unit goes back to the allocation pool at once (LCH-R16) and she is refunded in full (LCH-R21, ORD-R06).
        await WaitForCountsAsync(admin, id, skuId, held: 0, sold: 1);
        var payment = await Poll.UntilAsync(
            () => admin.Http.GetJsonAsync($"/api/admin/payments/{annOrderId}"),
            v => Items(v, "refunds").Any(r => Text(r, "status") == "succeeded"),
            "the refund of the cancelled pre-order to succeed");
        Assert.Equal(Cents(annPaid, "totalCents"), Cents(Assert.Single(Items(payment, "refunds")), "amountCents"));

        // One unit arrives: with her backorder gone it is Bea's, so nothing stays on backorder, and at the release date Bea's order is paid. Ann's stays cancelled.
        await ReceiveAsync(warehouse, skuId, 1);
        var level = await Poll.UntilAsync(() => StockAsync(warehouse, skuId), s => s is { } stock && Cents(stock, "committed") == 1 && Cents(stock, "backordered") == 0, "the unit to be allocated to the only waiting pre-order");
        Assert.Equal(0, Cents(level!.Value, "onHand"));
        await ReleaseSoonAsync(admin, id);
        await WaitForStatusAsync(bea, beaOrderId, "paid");
        await PackTaskAsync(beaOrderId);
        Assert.Equal("cancelled", Text(await GetOrderAsync(ann, annOrderId), "status"));
    }
}
