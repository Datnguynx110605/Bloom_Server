using static Bloom.E2E.Tests.Api.FulfillmentFlow;
using static Bloom.E2E.Tests.Flows.PurchaseFlow;
using static Bloom.E2E.Tests.Flows.ReturnFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// A parcel that does not arrive, as the customer, the warehouse and Support live it (HLD §8 "the delivery-failure flow follows the same shape" as §8.4; LLD 05 §6.3, §6.5; LLD 03 §6.7; LLD 02 §6.7; LLD 09 §5.3; product rules
/// ORD-R12, R13, R17, INV-R20). Each test ships its own order, then checks at each step what the customer sees (order, emails, notifications, money) and what the staff do. The refund is worked out here from the order's
/// prices: ORD-R17 gives back the full order total, the Express fee included. The tax rate and the fee are read from the order, because a global setting can change while the suite runs.
/// </summary>
public sealed class DeliveryFailureFlowTests
{
    [Fact]
    public async Task ParcelReturnedToSenderIsInspectedThenRefundedInFullWithTheFeeTheCouponAndTheStockAccountedFor() // HLD §8, ORD-R12, R17, PRM-R10, INV-R20, WAR-R05 (coverage ends), LLD 05 §6.3 RETURNED, §6.5, F-12, LLD 03 §6.7, LLD 02 §6.7, I-14
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var bea = await LaunchFlow.BuyerAsync();
        var (_, beaSku) = await Shop.ProductAsync(admin, stock: 2);
        var code = Text(await CouponAsync(admin, totalLimit: 1), "code");
        var parcel = await ShippedAsync(2, withPlan: true, shipping: "express", coupon: code);
        var (ann, orderId, serials) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId, parcel.Serials);

        // ORD-R17: the whole total comes back, so the test works it out: two devices less 10 %, tax on what they cost, the plan, and the Express fee.
        var order = await WaitForStatusAsync(ann, orderId, "shipped");
        var (number, fee) = (Text(order, "number"), Cents(order, "shippingCents"));
        Assert.True(fee > 0, "Express is not free");
        const long Gross = 2 * 19_900, Plan = 12_900;
        var net = Gross - Gross * 10 / 100;
        var total = net + Tax(net, Cents(order, "taxRateBp")) + Plan + fee;
        Assert.Equal(total, Cents(order, "totalCents"));

        // While the parcel is out, the coupon's only use is Ann's.
        await SetLineAsync(bea, beaSku, 1);
        await (await CheckoutRawAsync(bea, coupon: code)).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");

        // The carrier brings the parcel back. Support is told; the customer's order and money are as they were until the warehouse has inspected it (ORD-R12).
        await Fakes.TrackAsync(parcel.Tracking, "RETURNED");
        Assert.Equal("returned_to_sender", Text(await FailureAsync(support, parcel.ShipmentId, "confirmed"), "kind"));
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));

        // The warehouse opens it: one device is sealed, one is not.
        var recorded = await warehouse.Http.PostJsonAsync(
            $"{Route}/shipments/{parcel.ShipmentId}/returned-to-sender",
            new { units = new[] { new { serial = serials[0], outcome = "sealed" }, new { serial = serials[1], outcome = "failed" } } },
            Guid.NewGuid());
        Assert.Equal("resolved_refund", Text(recorded, "status"));

        // The customer's order ends in Delivery failed, the coupon use is back, and everything she paid returns to her card.
        var failed = await WaitForStatusAsync(ann, orderId, "delivery_failed");
        var last = Items(failed, "history")[^1];
        Assert.Equal(["shipped", "delivery_failed"], new[] { Text(last, "fromStatus"), Text(last, "toStatus") });
        Assert.True(Cents(await CheckoutAsync(bea, coupon: code), "discountCents") > 0);
        await AssertSingleRefundAsync(admin, orderId, total);

        // She is told in an email and in the app: first what happened to the parcel, then the refund.
        await MailAsync(ann, $"Delivery problem with order {number}", "sent it back to us");
        await NotificationAsync(ann, "order.delivery-failed");
        await MailAsync(ann, $"Your refund for order {number}", Dollars(total));
        await NotificationAsync(ann, "refund.issued", Dollars(total));

        // The sealed device is for sale again, the other one is damaged; the plan's coverage has ended with the order.
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "available") == 1 && Cents(s, "damaged") == 1, "1 available and 1 damaged unit");
        await Poll.UntilAsync(async () => Text(await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}"), "status"), s => s == "cancelled", "the plan's coverage to be cancelled");
    }

    [Fact]
    public async Task LostParcelConfirmedBySupportIsRefundedInFullAndTheUnitIsWrittenOff() // ORD-R13 (refund), R17, LLD 05 §6.3 FAILURE, §6.5 ConfirmLost(refund), F-08, LLD 02 §6.7 mark-lost-in-transit
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        var order = await WaitForStatusAsync(ann, orderId, "shipped");
        var number = Text(order, "number");
        var total = 19_900 + Tax(19_900, Cents(order, "taxRateBp")); // standard shipping is free
        Assert.Equal(total, Cents(order, "totalCents"));

        // The carrier reports the parcel lost: Support has it flagged and decides; the customer's order is unchanged meanwhile.
        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        var flagged = await FailureAsync(support, parcel.ShipmentId, "possibly_lost");
        Assert.Equal("lost", Text(flagged, "kind"));
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));

        // Support confirms it is lost and refunds.
        var confirmed = await support.Http.PostJsonAsync($"{Route}/shipments/{parcel.ShipmentId}/lost", new { resolution = "refund" }, Guid.NewGuid());
        Assert.Equal("resolved_refund", Text(confirmed, "status"));
        await WaitForStatusAsync(ann, orderId, "delivery_failed");
        await AssertSingleRefundAsync(admin, orderId, total);
        await MailAsync(ann, $"Delivery problem with order {number}", "lost the package");
        await NotificationAsync(ann, "order.delivery-failed");
        await MailAsync(ann, $"Your refund for order {number}", Dollars(total));
        await NotificationAsync(ann, "refund.issued", Dollars(total));

        // The unit is written off as lost in transit, not put back on the shelf.
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "lost") == 1, "1 lost unit");
        Assert.Equal(0, Cents(await StockUntilAsync(parcel.SkuId, _ => true, "a stock row"), "available"));
    }

    [Fact]
    public async Task LostParcelReshippedFromStockKeepsTheOrderShippedUntilTheReplacementArrives() // ORD-R13 (reship), R15, LLD 05 §6.5 ConfirmLost(reship), §6.1, F-13, LLD 02 §6.9 CommitForReship, §6.7
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var ann = await LaunchFlow.BuyerAsync();
        var (_, skuId, stock) = await SerializedProductAsync(admin, 2); // one unit to ship and a spare for the reship
        var (orderId, task) = await PaidAsync(ann, skuId, 1);
        var (_, shipment) = await PackAsync(warehouse, task, [stock[0]]);
        var original = Text(await HandOverAsync(warehouse, Id(shipment)), "trackingNumber");
        var number = Text(await WaitForStatusAsync(ann, orderId, "shipped"), "number");

        await Fakes.TrackAsync(original, "FAILURE");
        await FailureAsync(support, Id(shipment), "possibly_lost");
        var reshipped = await support.Http.PostJsonAsync($"{Route}/shipments/{Id(shipment)}/lost", new { resolution = "reship" }, Guid.NewGuid());
        Assert.Equal("resolved_reship", Text(reshipped, "status"));

        // The customer is not refunded and the order stays Shipped; the warehouse has a pack task for the replacement.
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        var reshipTask = await PackTaskAsync(orderId);
        Assert.Equal("reship", Text(reshipTask, "kind"));
        await StockUntilAsync(skuId, s => Cents(s, "lost") == 1, "the original unit lost in transit");

        // The warehouse packs the spare unit and hands it over; the carrier delivers it, and only then the order is Delivered.
        var (_, replacement) = await PackAsync(warehouse, reshipTask, [stock[1]]);
        var tracking = Text(await HandOverAsync(warehouse, Id(replacement)), "trackingNumber");
        Assert.NotEqual(original, tracking);
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        await Fakes.TrackAsync(tracking, "TRANSIT");
        await Fakes.TrackAsync(tracking, "DELIVERED");
        await WaitForStatusAsync(ann, orderId, "delivered");
        await MailAsync(ann, $"Order {number} was delivered");

        // Nothing was refunded and the customer was never told of a failed delivery; the spare is gone from the shelf.
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));
        var types = await NotificationTypesAsync(ann);
        Assert.DoesNotContain("order.delivery-failed", types);
        Assert.DoesNotContain("refund.issued", types);
        await StockUntilAsync(skuId, s => Cents(s, "available") == 0 && Cents(s, "lost") == 1, "no unit available and 1 lost");
    }

    [Fact]
    public async Task DismissedPossiblyLostFlagChangesNothingAndTheParcelIsThenDelivered() // ORD-R13 (Support decides), LLD 05 §6.5 DismissPossiblyLost, §6.3, F-08
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        var number = Text(await WaitForStatusAsync(ann, orderId, "shipped"), "number");

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        await FailureAsync(support, parcel.ShipmentId, "possibly_lost");
        Assert.Equal("dismissed", Text(await support.Http.PostJsonAsync($"{Route}/shipments/{parcel.ShipmentId}/dismiss", new { }), "status"));
        await FailureAsync(support, parcel.ShipmentId, "dismissed");

        // The customer's order, money and inbox are as they were.
        Assert.Equal("shipped", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));

        // The parcel turns up: the order is Delivered, with the delivery email, and no failure ever reached the customer.
        await Fakes.TrackAsync(parcel.Tracking, "DELIVERED");
        await WaitForStatusAsync(ann, orderId, "delivered");
        await MailAsync(ann, $"Order {number} was delivered");
        var types = await NotificationTypesAsync(ann);
        Assert.DoesNotContain("order.delivery-failed", types);
        Assert.DoesNotContain("refund.issued", types);
    }

    [Fact]
    public async Task PossiblyLostParcelThatIsDeliveredLaterIsDismissedByItself() // LLD 05 §8 ("flagged possibly lost, then delivered": DELIVERED applies, flag dismissed automatically), §6.3
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        var parcel = await ShippedAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        await WaitForStatusAsync(ann, orderId, "shipped");

        await Fakes.TrackAsync(parcel.Tracking, "FAILURE");
        await FailureAsync(support, parcel.ShipmentId, "possibly_lost");
        await Fakes.TrackAsync(parcel.Tracking, "DELIVERED");

        await WaitForStatusAsync(ann, orderId, "delivered");
        await FailureAsync(support, parcel.ShipmentId, "dismissed");
        Assert.DoesNotContain("order.delivery-failed", await NotificationTypesAsync(ann));
    }
}
