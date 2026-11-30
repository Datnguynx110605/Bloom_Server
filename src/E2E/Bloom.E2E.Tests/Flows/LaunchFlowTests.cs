using System.Text.Json;
using static Bloom.E2E.Tests.Flows.LaunchFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// Launch to checkout as customers live it (HLD §8.1; LLD 01 §6; LLD 03 §6.2; product rules LCH). Every test opens its own launch (12 s ahead, 10 admissions a second) and acts out real
/// customers step by step: join the room before launch time, poll until admitted, check out with the pass, pay through the Stripe fake. The catalog manager's view of the SKU counters is
/// read after each step, and every read checks BI-01.
///
/// Not reachable black-box, so not tested here (the order service answers before launch can):
/// - <c>SKU_NOT_IN_LAUNCH</c> (LLD 01 §5.4): order refuses a line outside the launch first, as <c>MIXED_LAUNCH_ORDER</c> (LLD 03 §6.2 step 3), which is tested.
/// - <c>HOLD_CONFLICT</c>: it needs the same order id held again with other lines, but the order id is fixed by the Idempotency-Key and the key's answer is replayed (tested: a replay gives the
///   same order and one hold).
/// A launch SKU with allocation 2 admits two passes at most (LCH-R08, L-08: passes never pass the units left), so the buyer who is told <c>SOLD_OUT</c> in the sold-out test comes from a launch
/// of 3 units and 3 passes.
/// </summary>
public sealed class LaunchFlowTests
{
    [Fact]
    public async Task CustomersJoinBeforeOpeningGetAPassPayAndSeeTheirPreorderAwaitingStock() // HLD §8.1, LCH-R05 to R09, R15, R19, BI-01, LLD 01 §6.1 to §6.6, LLD 03 §6.2, §6.4, LLD 09 §5.3
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var (ann, bea) = (await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 1, stock: 2);

        // The room opens 15 minutes before launch time (LCH-R05): both customers join before the launch opens, and queue.
        Assert.Equal("open", Text(await Users.Anonymous().GetJsonAsync($"/api/launches/{id}"), "waitingRoomState"));
        Assert.Equal("queued", Text(await JoinAsync(ann, id), "state"));
        Assert.Equal("queued", Text(await JoinAsync(bea, id), "state"));

        // From launch time they are admitted and get a pass that lasts 10 minutes (LCH-R08, R09). A pass holds nothing yet.
        var (annPass, beaPass) = (await AdmittedAsync(ann, id), await AdmittedAsync(bea, id));
        foreach (var pass in new[] { annPass, beaPass })
        {
            Assert.Matches(@"^[\w-]+\.[\w-]+$", pass.Pass);
            Assert.InRange(pass.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(11));
        }
        Assert.Equal(new Counts(2, 0, 0), await CountsAsync(admin, id, skuId));
        await StorefrontOpenAsync(productId);

        // Checkout with the pass starts a 15-minute reservation against the allocation (LCH-R15) and gives the Stripe page to pay on.
        var annCheckout = await CheckoutAsync(annPass, id, skuId);
        Assert.False(string.IsNullOrEmpty(Text(annCheckout, "number")));
        Assert.False(string.IsNullOrEmpty(Text(annCheckout, "paymentUrl")));
        Assert.Equal(19900, Cents(annCheckout, "subtotalCents"));
        var pending = await GetOrderAsync(ann, Text(annCheckout, "orderId"));
        Assert.Equal("pending_payment", Text(pending, "status"));
        Assert.Equal("launch", Text(pending, "kind"));
        Assert.Equal(id.ToString(), Text(pending, "launchId"));
        var line = Assert.Single(Items(pending, "lines"));
        Assert.Equal(skuId.ToString(), Text(line, "skuId"));
        Assert.Equal(1, Cents(line, "quantity"));
        var beaCheckout = await CheckoutAsync(beaPass, id, skuId);
        Assert.Equal(new Counts(2, 2, 0), await CountsAsync(admin, id, skuId));

        // Payment makes it a pre-order waiting for stock, and the customer gets the confirmation email (LLD 03 §6.4, LLD 09 §5.3).
        var annPaid = await PayPreorderAsync(ann, annCheckout);
        Assert.Equal("awaiting_stock", Text(annPaid, "status"));
        Assert.Equal("awaiting_stock", Text(Items(annPaid, "history")[^1], "toStatus"));
        await PayPreorderAsync(bea, beaCheckout);
        await Mailpit.WaitForAsync(ann.Email, $"Order {Text(annCheckout, "number")} is confirmed");
        await Mailpit.WaitForAsync(bea.Email, $"Order {Text(beaCheckout, "number")} is confirmed");
        await WaitForCountsAsync(admin, id, skuId, held: 0, sold: 2); // the paid orders settle the holds (LLD 01 §6.6)

        // The 2 units on hand were allocated to the two pre-orders at once, but they stay waiting for the release date (LCH-R19, LLD 02 §8).
        await Poll.UntilAsync(() => StockAsync(warehouse, skuId), s => s is { } stock && Cents(stock, "committed") == 2, "inventory to allocate the 2 units to the 2 pre-orders");
        Assert.Equal("awaiting_stock", Text(await GetOrderAsync(ann, Text(annCheckout, "orderId")), "status"));
    }

    [Fact]
    public async Task CheckoutNeedsAPassOfTheCustomerThatWorksOnce() // LCH-R22, LLD 01 §5.4 PASS_INVALID, PASS_ALREADY_USED, §6.5 steps 1 and 4, L-16, LR-03
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (ann, bea, cat) = (await BuyerAsync(), await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 3, limit: 3, stock: 3);
        await JoinAsync(ann, id);
        await JoinAsync(bea, id);
        var (annPass, beaPass) = (await AdmittedAsync(ann, id), await AdmittedAsync(bea, id));
        await StorefrontOpenAsync(productId);

        // Cat never queued: no pass, a pass of another account (the pass names its owner), then Ann's own pass with one character changed.
        await (await CheckoutRawAsync(cat, id, "", skuId)).ExpectErrorAsync(400, "PASS_INVALID");
        await (await CheckoutRawAsync(cat, id, annPass.Pass, skuId)).ExpectErrorAsync(400, "PASS_INVALID");
        await (await CheckoutRawAsync(ann, id, Tampered(annPass.Pass), skuId)).ExpectErrorAsync(400, "PASS_INVALID");
        Assert.Equal(new Counts(3, 0, 0), await CountsAsync(admin, id, skuId));

        // Those attempts used nobody's pass: Ann and Bea can still buy with theirs.
        var order = await CheckoutAsync(annPass, id, skuId);
        Assert.Equal("pending_payment", Text(await GetOrderAsync(ann, Text(order, "orderId")), "status"));
        await CheckoutAsync(beaPass, id, skuId);
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));

        // A pass is used up by the checkout it started: a second checkout with it is refused, and holds nothing (LCH-R22).
        await (await CheckoutRawAsync(ann, id, annPass.Pass, skuId)).ExpectErrorAsync(400, "PASS_ALREADY_USED");
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));
    }

    [Fact]
    public async Task AnAccountCannotBuyMoreThanThePurchaseLimitEvenWithANewPass() // LCH-R11, R12, BI-03, LLD 01 §5.4 LIMIT_EXCEEDED, §6.5 step 5, L-02, LR-03
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await BuyerAsync();
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 3, limit: 1, stock: 3);
        await JoinAsync(ann, id);
        var first = await AdmittedAsync(ann, id);
        await StorefrontOpenAsync(productId);

        // Two units against a limit of 1: refused, and the failed hold left the pass usable and nothing held.
        var info = await (await CheckoutRawAsync(ann, id, first.Pass, skuId, quantity: 2)).ExpectErrorAsync(400, "LIMIT_EXCEEDED");
        Assert.Equal(productId.ToString(), info.GetProperty("metadata").GetProperty("productId").GetString());
        Assert.Equal("1", info.GetProperty("metadata").GetProperty("remaining").GetString());
        Assert.Equal(new Counts(3, 0, 0), await CountsAsync(admin, id, skuId));
        var order = await CheckoutAsync(first, id, skuId);
        Assert.Equal(new Counts(3, 1, 0), await CountsAsync(admin, id, skuId));

        // The pass is used up, so Ann queues again (LCH-R22) and gets a new pass. The limit counts the unit in her checkout in progress (LCH-R12).
        await JoinAsync(ann, id);
        var second = await AdmittedAsync(ann, id);
        Assert.NotEqual(first.Pass, second.Pass);
        info = await (await CheckoutRawAsync(ann, id, second.Pass, skuId)).ExpectErrorAsync(400, "LIMIT_EXCEEDED");
        Assert.Equal("0", info.GetProperty("metadata").GetProperty("remaining").GetString());
        Assert.Equal(new Counts(3, 1, 0), await CountsAsync(admin, id, skuId));
        Assert.Equal("pending_payment", Text(await GetOrderAsync(ann, Text(order, "orderId")), "status")); // the first order is untouched
    }

    [Fact]
    public async Task TheLastBuyerOfASoldOutLaunchIsToldSoldOutAndHeldPlusSoldStayWithinTheAllocation() // BI-01, LCH-R03, R10, R17, LLD 01 §5.4 SOLD_OUT, §6.3 step 4, §6.5 step 7, L-04, LR-03
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (x, y, z, late) = (await BuyerAsync(), await BuyerAsync(), await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 3, limit: 2, stock: 3);
        foreach (var buyer in new[] { x, y, z }) await JoinAsync(buyer, id);
        var (xPass, yPass, zPass) = (await AdmittedAsync(x, id), await AdmittedAsync(y, id), await AdmittedAsync(z, id)); // 3 units, 3 passes
        await StorefrontOpenAsync(productId);

        await CheckoutAsync(xPass, id, skuId, 2);
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));

        // Y asks for two with one left: SOLD_OUT names the SKU, holds nothing, and the pass still works for what is left (LR-03).
        var info = await (await CheckoutRawAsync(y, id, yPass.Pass, skuId, quantity: 2)).ExpectErrorAsync(400, "SOLD_OUT");
        Assert.Equal(skuId.ToString(), info.GetProperty("metadata").GetProperty("skuId").GetString());
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));
        await CheckoutAsync(yPass, id, skuId);
        Assert.Equal(new Counts(3, 3, 0), await CountsAsync(admin, id, skuId)); // exactly the allocation

        // Z, with a pass but nothing left, is told sold out; the counters do not move.
        await (await CheckoutRawAsync(z, id, zPass.Pass, skuId)).ExpectErrorAsync(400, "SOLD_OUT");
        Assert.Equal(new Counts(3, 3, 0), await CountsAsync(admin, id, skuId));

        // Anyone who looks now sees the room is sold out (checkouts in progress keep it open, LCH-R17): at first the cached state may still say they are not in the queue.
        await Poll.UntilAsync(
            async () =>
            {
                var response = await late.Http.SendAsync(HttpMethod.Get, Room(id));
                return response.IsSuccessStatusCode ? Text(await Client.JsonAsync(response), "state") : Text(await response.ExpectErrorAsync(404, "NOT_IN_QUEUE"), "reason");
            },
            state => state == "sold_out",
            "the waiting room to show sold_out");
    }

    [Fact]
    public async Task WhenEverythingIsSoldTheRoomClosesAndAPassNoLongerBuys() // LCH-R23, LLD 01 §5.4 LAUNCH_NOT_OPEN, WAITING_ROOM_CLOSED, §6.4 step 5, §6.5 step 3, L-12
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (a, b, c, late) = (await BuyerAsync(), await BuyerAsync(), await BuyerAsync(), await BuyerAsync());
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 2, stock: 2);
        foreach (var buyer in new[] { a, b, c }) await JoinAsync(buyer, id);
        var (first, second, queued) = await TwoOfThreeAsync(id, a, b, c);
        await StorefrontOpenAsync(productId);

        // The first buyer takes both units and pays: sold equals the allocation and no checkout is in progress, so the room closes for good.
        var checkout = await CheckoutAsync(first, id, skuId, 2);
        Assert.Equal(new Counts(2, 2, 0), await CountsAsync(admin, id, skuId));
        await PayPreorderAsync(first.Customer, checkout);
        await WaitForCountsAsync(admin, id, skuId, held: 0, sold: 2);
        await Poll.UntilAsync(() => admin.Http.GetJsonAsync($"{Admin}/{id}"), l => l.TryGetProperty("waitingRoomClosedAt", out _), $"the room of launch {id} to close");

        // The customer still queued is told it is over, the one holding a pass cannot buy with it, and nobody can join any more.
        await Poll.UntilAsync(() => StatusAsync(queued, id), s => Text(s, "state") == "closed", "the queued customer to be told the room is closed");
        await (await CheckoutRawAsync(second.Customer, id, second.Pass, skuId)).ExpectErrorAsync(400, "LAUNCH_NOT_OPEN");
        await (await late.Http.SendAsync(HttpMethod.Post, Room(id))).ExpectErrorAsync(400, "WAITING_ROOM_CLOSED");
        Assert.Equal(new Counts(2, 0, 2), await CountsAsync(admin, id, skuId));
    }

    [Fact]
    public async Task ACheckoutReplayWithTheSameKeyGivesTheSameOrderAndOneHold() // LLD 03 §6.2 (idempotent checkout), §5.4 IDEMPOTENCY_KEY_REUSED, 00-reliability §7.4, LLD 01 §6.5 step 2, BI-01
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await BuyerAsync();
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 2, stock: 2);
        await JoinAsync(ann, id);
        var pass = await AdmittedAsync(ann, id);
        await StorefrontOpenAsync(productId);

        var key = Guid.NewGuid();
        var first = await Client.JsonAsync(await CheckoutRawAsync(ann, id, pass.Pass, skuId, key: key));
        var replay = await Client.JsonAsync(await CheckoutRawAsync(ann, id, pass.Pass, skuId, key: key)); // a timeout and a retry look like this
        Assert.Equal(Text(first, "orderId"), Text(replay, "orderId"));
        Assert.Equal(Text(first, "number"), Text(replay, "number"));
        Assert.Equal(Text(first, "paymentUrl"), Text(replay, "paymentUrl"));
        Assert.Equal(new Counts(2, 1, 0), await CountsAsync(admin, id, skuId)); // one hold, not two
        Assert.Single(Items(await ann.Http.GetJsonAsync("/api/orders")));

        // The key is bound to the first request: another address with it is refused, and still nothing new is held.
        await (await CheckoutRawAsync(ann, id, pass.Pass, skuId, key: key, shipTo: Address(zip: "10001", city: "New York", state: "NY"))).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED");
        Assert.Equal(new Counts(2, 1, 0), await CountsAsync(admin, id, skuId));
    }

    [Fact]
    public async Task ALaunchOrderHoldsOnlyItemsOfItsLaunch() // LCH-R13, LLD 03 §5.4 MIXED_LAUNCH_ORDER, §6.2 step 3 (LLD 01 SKU_NOT_IN_LAUNCH is never reached: order answers first)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await BuyerAsync();
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 2, stock: 2);
        var (_, regularSku) = await Shop.ProductAsync(admin);
        var (_, _, otherLaunchSku) = await Shop.LaunchAsync(admin, allocation: 1, purchaseLimit: 1, stock: 1, TimeSpan.FromHours(2), admissionRate: 5);
        await JoinAsync(ann, id);
        var pass = await AdmittedAsync(ann, id);
        await StorefrontOpenAsync(productId);

        // A regular item, an item of another launch, and the launch's own item with either of them: all refused before anything is held.
        await (await CheckoutRawAsync(ann, id, pass.Pass, regularSku)).ExpectErrorAsync(400, "MIXED_LAUNCH_ORDER");
        await (await CheckoutRawAsync(ann, id, pass.Pass, otherLaunchSku)).ExpectErrorAsync(400, "MIXED_LAUNCH_ORDER");
        await (await CheckoutLinesRawAsync(ann, id, pass.Pass, [(skuId, 1), (regularSku, 1)])).ExpectErrorAsync(400, "MIXED_LAUNCH_ORDER");
        Assert.Equal(new Counts(2, 0, 0), await CountsAsync(admin, id, skuId));

        // The pass was not used up: the launch's own item still goes through.
        await CheckoutAsync(pass, id, skuId);
        Assert.Equal(new Counts(2, 1, 0), await CountsAsync(admin, id, skuId));
    }

    [Fact]
    public async Task AllocationCannotBeLoweredBelowTheHeldUnitsButCanBeRaised() // LCH-R24, LLD 01 §5.4 ALLOCATION_DECREASE_NOT_ALLOWED, §6.7 SetAllocation, L-13, BI-01
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await BuyerAsync();
        var (id, productId, skuId) = await LaunchAsync(admin, allocation: 3, limit: 3, stock: 3);
        await JoinAsync(ann, id);
        var pass = await AdmittedAsync(ann, id);
        await StorefrontOpenAsync(productId);
        await CheckoutAsync(pass, id, skuId, 2);
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));

        // Below the held count and equal to it are both a decrease, whatever the held count: nothing changes.
        foreach (var allocation in new[] { 1, 2, 0 })
        {
            var version = Cents(await admin.Http.GetJsonAsync($"{Admin}/{id}"), "version");
            await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{id}/skus/{skuId}/allocation", new { allocation, version })).ExpectErrorAsync(400, "ALLOCATION_DECREASE_NOT_ALLOWED");
        }
        Assert.Equal(new Counts(3, 2, 0), await CountsAsync(admin, id, skuId));

        // More units for sale is allowed, and the held units stay held.
        var current = Cents(await admin.Http.GetJsonAsync($"{Admin}/{id}"), "version");
        await admin.Http.PutJsonAsync($"{Admin}/{id}/skus/{skuId}/allocation", new { allocation = 4, version = current });
        Assert.Equal(new Counts(4, 2, 0), await CountsAsync(admin, id, skuId));
    }

    /// <summary>
    /// The pass lifetime is 10 minutes (LCH-R09) and it is signed into the token and kept in Redis, not in the launch database, so there is nothing to backdate: this test waits it out.
    /// It is its own class so it is easy to filter out (<c>FullyQualifiedName!~AnExpiredPassFlow</c>), and it takes about 11 minutes (tests run one at a time, so the full run waits for it).
    /// </summary>
    public sealed class AnExpiredPassFlow
    {
        [Fact]
        public async Task AnUnusedPassExpiresAfterTenMinutesAndTheCustomerQueuesAgain() // LCH-R09, R22, LLD 01 §5.4 PASS_EXPIRED, NOT_IN_QUEUE, §6.5 step 1, §8 (pass expires unused)
        {
            Stack.Require();
            var admin = await Users.AdminAsync();
            var ann = await BuyerAsync();
            var (id, productId, skuId) = await LaunchAsync(admin, allocation: 2, limit: 1, stock: 2);
            await JoinAsync(ann, id);
            var pass = await AdmittedAsync(ann, id);
            await StorefrontOpenAsync(productId);

            // The customer leaves the pass unused until 5 s after its expiry.
            await Task.Delay(pass.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            admin = await Users.AdminAsync(); // the sign-in above may be 10 min old, and an access token lives 15 min (LLD 06 §4.3): the wait outlasts it
            await (await CheckoutRawAsync(ann, id, pass.Pass, skuId)).ExpectErrorAsync(400, "PASS_EXPIRED");
            Assert.Equal(new Counts(2, 0, 0), await CountsAsync(admin, id, skuId));

            // The room no longer knows them; they join at the back, get a new pass and buy with it.
            await (await ann.Http.SendAsync(HttpMethod.Get, Room(id))).ExpectErrorAsync(404, "NOT_IN_QUEUE");
            await JoinAsync(ann, id);
            var renewed = await AdmittedAsync(ann, id);
            Assert.NotEqual(pass.Pass, renewed.Pass);
            await CheckoutAsync(renewed, id, skuId);
            Assert.Equal(new Counts(2, 1, 0), await CountsAsync(admin, id, skuId));
        }
    }
}
