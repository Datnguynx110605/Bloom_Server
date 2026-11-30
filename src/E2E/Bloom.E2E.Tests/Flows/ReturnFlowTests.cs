using static Bloom.E2E.Tests.Api.FulfillmentFlow;
using static Bloom.E2E.Tests.Flows.PurchaseFlow;
using static Bloom.E2E.Tests.Flows.ReturnFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// Return to refund as the customer, the warehouse and Support live it (HLD §8.4; LLD 05 §6.4; LLD 03 §6.7; LLD 09 §5.3; product rules RET, WAR, ORD-R07). Each test delivers its own order, then acts step by step and checks
/// what each person sees: the return, the order, the email in Mailpit, the in-app notification, the refund and the stock. Refund amounts are worked out here from the rules (RET-R06, R07, R13, R14, LLD 05 §6.4.1) and the
/// order's own prices; the tax rate and the Express fee are read from the order, because a global setting can change while the suite runs. Customers wait out a 429, because a flow polls.
/// </summary>
public sealed class ReturnFlowTests
{
    [Fact]
    public async Task CustomerReturnsTwoDevicesInTwoRequestsAndGetsEachShareThenThePlanAndThenTheExpressFee() // HLD §8.4, RET-R01, R02, R03, R04, R05, R06, R09, R11, R12, R13, WAR-R05, ORD-R07, LLD 05 §6.4, §6.4.1, LLD 03 §6.7, O-19, F-11
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync(2, withPlan: true, shipping: "express");
        var (ann, orderId, serials) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId, parcel.Serials);

        // What the rules make of this order: two devices and a plan, tax on the devices only, the Express fee on top.
        var order = await GetOrderAsync(ann, orderId);
        var number = Text(order, "number");
        var fee = Cents(order, "shippingCents");
        Assert.True(fee > 0, "Express is not free");
        const long Plan = 12_900;
        var paid = 2 * 19_900 + Tax(2 * 19_900, Cents(order, "taxRateBp"));
        Assert.Equal(paid, Cents(Line(order, 1), "paidCents"));
        Assert.Equal(paid + Plan + fee, Cents(order, "totalCents"));
        var (first, second) = (Share(paid, 2, last: false), Share(paid, 2, last: true));
        var firstRefund = first + Plan; // the plan of the first serial is refunded with its device (WAR-R05)
        var secondRefund = second + fee; // the request that completes the order also gets the Express fee, once (RET-R13)

        // Return of the first device: the request, then the label the customer can print.
        var requested = await RequestAsync(ann, orderId);
        var returnId = Id(requested);
        Assert.Equal("requested", Text(requested, "status"));
        var labelled = await ReturnAsync(ann, returnId, "label_issued");
        Assert.StartsWith("https://", Text(labelled, "labelUrl"));
        Assert.Contains(Text(labelled, "labelUrl"), (await MailAsync(ann, $"Your return label for order {number}")).Text);
        await NotificationAsync(ann, "return.label-issued");
        Assert.Equal("delivered", Text(await GetOrderAsync(ann, orderId), "status")); // nothing is decided yet (ORD-R07)

        // The carrier scans the label, the warehouse receives the parcel and records what is in it.
        Assert.Equal("in_transit", Text(await InTransitAsync(ann, labelled), "status"));
        Assert.Equal("received", Text(await ReceiveAsync(warehouse, returnId), "status"));
        Assert.Equal("received", Text(await ReturnAsync(ann, returnId, "received"), "status"));
        await MailAsync(ann, $"We received your return for order {number}");
        await NotificationAsync(ann, "return.received");
        var inspected = await InspectAsync(warehouse, returnId, [serials[0]]);
        Assert.Equal("ok", Text(Items(inspected, "units")[0], "inspectionResult"));
        await ReturnAsync(ann, returnId, "inspected");

        // Support accepts it in full: the device's share and its plan, no Express fee yet because the other device is still the customer's (RET-R06, R13).
        var decided = await DecideAsync(support, returnId, ("full", 0));
        Assert.Equal(firstRefund, Cents(decided, "amountCents"));
        Assert.Equal([(1, first), (2, Plan)], Items(decided, "lines").Select(l => (l.GetProperty("lineNo").GetInt32(), Cents(l, "amountCents"))).OrderBy(l => l.Item1).ToArray());
        var unit = Items(await ReturnAsync(ann, returnId, "decided"), "units").Single(u => u.GetProperty("lineNo").GetInt32() == 1); // the plan may be listed beside it: the docs do not say
        Assert.Equal(("full", first), (Text(unit, "decision"), Cents(unit, "refundCents")));

        // The customer sees it on the order, in the emails and in the app, and the money goes back to the card.
        var partlyReturned = await WaitForStatusAsync(ann, orderId, "partially_returned");
        Assert.Equal(1, Line(partlyReturned, 1).GetProperty("returnedQty").GetInt32());
        await MailAsync(ann, $"Your return for order {number} was reviewed", Dollars(firstRefund));
        await NotificationAsync(ann, "return.decided");
        await AssertSingleRefundAsync(admin, orderId, firstRefund);
        await MailAsync(ann, $"Your refund for order {number}", Dollars(firstRefund));
        await NotificationAsync(ann, "refund.issued", Dollars(firstRefund));
        await Poll.UntilAsync(() => GetOrderAsync(ann, orderId), o => Cents(Line(o, 1), "refundedCents") == first && Cents(Line(o, 2), "refundedCents") == Plan, "the order's lines to show what was refunded");

        // The plan ends with the refund, the returned device is held and never resold (RET-R09, INV-R16).
        Assert.Equal("cancelled", Text(await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}"), "status"));
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "returned") == 1, "1 returned unit");

        // The second device: the same journey, and now the order is complete.
        var rest = await OneUnitReturnAsync(ann, warehouse, support, orderId, serials[1]);
        Assert.Equal(secondRefund, Cents(rest, "amountCents"));
        var returned = await WaitForStatusAsync(ann, orderId, "returned");
        Assert.Equal(2, Line(returned, 1).GetProperty("returnedQty").GetInt32());
        await MailAsync(ann, $"Your return for order {number} was reviewed", Dollars(secondRefund));
        await MailAsync(ann, $"Your refund for order {number}", Dollars(secondRefund));
        await NotificationAsync(ann, "refund.issued", Dollars(secondRefund));
        var view = await Poll.UntilAsync(() => PaymentViewAsync(admin, orderId), v => Items(v, "refunds").Count(r => Text(r, "status") == "succeeded") == 2, "both refunds to succeed", TimeSpan.FromSeconds(60));
        Assert.Equal(new[] { firstRefund, secondRefund }.Order(), Items(view, "refunds").Select(r => Cents(r, "amountCents")).Order());
        Assert.Equal(paid + Plan + fee, Cents(view.GetProperty("payment"), "refundedCents")); // everything paid is back, never more (RET-R12)
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "returned") == 2, "2 returned units");
        Assert.Equal(0, Cents((await StockUntilAsync(parcel.SkuId, _ => true, "a stock row")), "available")); // none of them is for sale
    }

    [Fact]
    public async Task PartialRefundSplitsPriceAndTaxInProportionAndTheExpressFeeFollowsTheCompletedOrder() // RET-R05, R07, R13 (partial counts), R14, LLD 05 §6.4.1 steps 2 and 4, F-10, LLD 03 §6.7 (partial counts as accepted)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync(1, shipping: "express");
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        var order = await GetOrderAsync(ann, orderId);
        var number = Text(order, "number");
        var (tax, fee) = (Tax(19_900, Cents(order, "taxRateBp")), Cents(order, "shippingCents"));
        var share = 19_900 + tax; // one unit, so the whole line
        const long Partial = 5_000; // Support enters one amount, at most the unit's share (RET-R07)
        var expectedTax = TaxPart(Partial, tax, share);
        Assert.Equal(share, Cents(Line(order, 1), "paidCents"));
        Assert.True(fee > 0 && Partial < share);

        var decided = await OneUnitReturnAsync(ann, warehouse, support, orderId, parcel.Serials[0], "partial", Partial);

        // Only the partial amount for the device, plus the Express fee because this unit completes the order (RET-R13: full or partial).
        Assert.Equal(Partial + fee, Cents(decided, "amountCents"));
        var unit = Items(await ReturnAsync(ann, Text(decided, "returnId"), "decided"), "units").Single();
        Assert.Equal(("partial", Partial, expectedTax), (Text(unit, "decision"), Cents(unit, "refundCents"), Cents(unit, "refundTaxCents")));
        Assert.Equal("returned", Text(await WaitForStatusAsync(ann, orderId, "returned"), "status"));
        await AssertSingleRefundAsync(admin, orderId, Partial + fee);
        await MailAsync(ann, $"Your return for order {number} was reviewed", Dollars(Partial + fee));
        await MailAsync(ann, $"Your refund for order {number}", Dollars(Partial + fee));
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "returned") == 1, "1 returned unit"); // a partial refund still takes the unit back
    }

    [Fact]
    public async Task RejectedReturnRefundsNothingAndTheOrderStaysDelivered() // RET-R05, R08, R09 (rejected units are not taken in), LLD 05 §6.4.1 steps 6 and 7 (no refund command), LLD 03 §6.7 (a decision with no accepted units leaves the status)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        var number = Text(await GetOrderAsync(ann, orderId), "number");

        var requested = await RequestAsync(ann, orderId);
        var returnId = Id(requested);
        await InTransitAsync(ann, await ReturnAsync(ann, returnId, "label_issued"));
        await ReceiveAsync(warehouse, returnId);

        // The warehouse finds the device damaged, and Support rejects it.
        var inspected = await InspectAsync(warehouse, returnId, [parcel.Serials[0]], "damaged");
        Assert.Equal("damaged", Text(Items(inspected, "units")[0], "inspectionResult"));
        var decided = await DecideAsync(support, returnId, ("reject", 0));
        Assert.Equal(0, Cents(decided, "amountCents"));
        Assert.Equal("", Text(decided, "refundId")); // no refund command at all
        var unit = Items(await ReturnAsync(ann, returnId, "decided"), "units").Single();
        Assert.Equal(("reject", 0L), (Text(unit, "decision"), Cents(unit, "refundCents")));

        // The customer is told the result, with nothing refunded.
        await MailAsync(ann, $"Your return for order {number} was reviewed", Dollars(0));
        await NotificationAsync(ann, "return.decided");
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); // a wrongly sent refund would have reached the payment and the order by now
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));
        Assert.Equal("delivered", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.DoesNotContain("refund.issued", await NotificationTypesAsync(ann));
        Assert.Equal(0, Cents(await StockUntilAsync(parcel.SkuId, _ => true, "a stock row"), "returned")); // the unit goes back to the customer, not to the shelf
    }

    [Fact]
    public async Task ReturnAfterTheWindowIsRefusedAndOneInsideItIsAccepted() // RET-R01 (14 days from delivery), LLD 05 §6.4 RequestReturn, §5.4 RETURN_WINDOW_CLOSED, §8
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var parcel = await DeliveredAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);

        // The delivery was 15 days ago: the order and fulfillment both hold the delivery time.
        await BackdateDeliveryAsync(orderId, 15);
        await (await TryRequestAsync(ann, orderId)).ExpectErrorAsync(400, "RETURN_WINDOW_CLOSED");
        Assert.Empty(Items(await ann.Http.GetJsonAsync("/api/returns")));
        Assert.Equal("delivered", Text(await GetOrderAsync(ann, orderId), "status"));
        Assert.Empty(Items(await PaymentViewAsync(admin, orderId), "refunds"));

        // 13 days ago it is still inside the window, so the same request gets a return and a label.
        await BackdateDeliveryAsync(orderId, 13);
        var requested = await RequestAsync(ann, orderId);
        Assert.Equal("label_issued", Text(await ReturnAsync(ann, Id(requested), "label_issued"), "status"));
    }

    [Fact]
    public async Task SameUnitCannotBeReturnedTwiceWhileOpenOrOnceRefunded() // RET-R02, R12, LLD 05 §6.4 RequestReturn (units ≤ quantity − refunded − open), §5.4 RETURN_QUANTITY_EXCEEDED, FR-02
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync();
        var (ann, orderId) = (LaunchFlow.Patient(parcel.Customer), parcel.OrderId);
        var order = await GetOrderAsync(ann, orderId);
        var total = 19_900 + Tax(19_900, Cents(order, "taxRateBp")); // one device, standard shipping is free (LLD 03 §6.3)
        Assert.Equal(total, Cents(order, "totalCents"));

        var returnId = Id(await RequestAsync(ann, orderId));
        await (await TryRequestAsync(ann, orderId)).ExpectErrorAsync(400, "RETURN_QUANTITY_EXCEEDED"); // the one unit is in an open request

        await InTransitAsync(ann, await ReturnAsync(ann, returnId, "label_issued"));
        await ReceiveAsync(warehouse, returnId);
        await InspectAsync(warehouse, returnId, [parcel.Serials[0]]);
        await DecideAsync(support, returnId, ("full", 0));
        await (await TryRequestAsync(ann, orderId)).ExpectErrorAsync(400, "RETURN_QUANTITY_EXCEEDED"); // the unit is refunded

        // One request, one refund of what was paid (standard shipping is free, so no fee) and one unit on the shelf of returns.
        await AssertSingleRefundAsync(admin, orderId, total);
        Assert.Single(Items(await ann.Http.GetJsonAsync("/api/returns")));
        await StockUntilAsync(parcel.SkuId, s => Cents(s, "returned") == 1, "1 returned unit");
    }

    /// <summary>Moves the delivery of the order <paramref name="days"/> days into the past in the order service (what the customer's order says) and in fulfillment (which decides the return window, LLD 05 §6.4).</summary>
    private static async Task BackdateDeliveryAsync(string orderId, int days)
    {
        var id = Guid.Parse(orderId);
        await Db.BackdateAsync("bloom_order", $"UPDATE orders SET delivered_at = now() - interval '{days} days' WHERE id = $1", id);
        await Db.BackdateAsync("bloom_fulfillment", $"UPDATE order_accounts SET delivered_at = now() - interval '{days} days' WHERE order_id = $1", id);
    }
}
