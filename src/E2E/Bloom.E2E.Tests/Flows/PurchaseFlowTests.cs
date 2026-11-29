using System.Text.Json;
using Bloom.E2E.Tests.Api;
using static Bloom.E2E.Tests.Api.FulfillmentFlow;
using static Bloom.E2E.Tests.Flows.PurchaseFlow;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>
/// A regular purchase as customers and staff live it (HLD §8.2; LLD 03 §6; LLD 05 §6; LLD 09 §5.3; product rules CHK, ORD, WAR, REV, ACC). Each test makes its own customers,
/// products and coupons, acts step by step and checks at each step what the person sees: the order, the email in Mailpit, the in-app notification, the warranty.
/// Customers wait out a 429 (<see cref="LaunchFlow.BuyerAsync"/>), because a flow polls.
///
/// Express: the fee is a global setting that <see cref="OrderApiTests.ExpressFeeIsSetByAdminAndChargedAtCheckout"/> changes while it runs, so the express test asserts the shipping
/// fee the checkout itself returned (it must be above 0 and be what the order, the total and the payment carry), never a number.
/// </summary>
public sealed class PurchaseFlowTests
{
    [Fact]
    public async Task CustomerBuysADeviceWithAWarrantyPlanAndFollowsItToDelivery() // HLD §8.2, CHK-R04, R05, R07, R08, R11, R12, R19, ORD-R02, R04, R08 to R11, WAR-R02, R03, NTF (LLD 09 §5.3), O-01, P-01
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var shopper = Users.Anonymous();
        var ann = await LaunchFlow.BuyerAsync();
        var (productId, skuId, serials) = await SerializedProductAsync(admin, 2, priceCents: 90_000);
        var planSku = await PlanSkuAsync(admin, productId, 12_900);

        // Browse: the storefront shows the device at its price and offers the plan that covers it (CAT-R07).
        var product = await Poll.UntilAsync(() => shopper.GetJsonAsync($"/api/catalog/products/{productId}"), p => Items(p, "warrantyPlans").Length == 1, "the storefront to offer the warranty plan");
        Assert.Equal(90_000, Cents(Assert.Single(Items(product, "skus")), "priceCents"));
        var offered = Assert.Single(Items(product, "warrantyPlans"));
        Assert.Equal(planSku.ToString(), Text(offered, "skuId"));
        Assert.Equal(12_900, Cents(offered, "priceCents"));
        Assert.Equal(12, offered.GetProperty("coverageMonths").GetInt32());

        // Cart: the device, then its plan (CHK-R02: the cart holds no stock).
        await SetLineAsync(ann, skuId, 1);
        var cart = await SetLineAsync(ann, planSku, 1, "warranty_plan", parentLineNo: 1);
        Assert.Equal([90_000L, 12_900L], Items(cart, "lines").Select(l => Cents(l, "priceCents")));
        await AvailableAsync(skuId, 2);

        // Checkout, standard shipping: prices locked, tax on the device only, shipping free, stock reserved, 15 minutes to pay (CHK-R04, R05, R07, R08).
        var checkout = await CheckoutAsync(ann);
        var (orderId, number) = (Text(checkout, "orderId"), Text(checkout, "number"));
        var pending = await GetOrderAsync(ann, orderId);
        var tax = Tax(90_000, Cents(pending, "taxRateBp"));
        Assert.Equal("pending_payment", Text(pending, "status"));
        Assert.Equal(102_900, Cents(checkout, "subtotalCents"));
        Assert.Equal(0, Cents(checkout, "discountCents"));
        Assert.Equal(tax, Cents(checkout, "taxCents"));
        Assert.Equal(0, Cents(checkout, "shippingCents"));
        Assert.Equal(102_900 + tax, Cents(checkout, "totalCents"));
        Assert.InRange(DateTimeOffset.Parse(Text(checkout, "deadlineAt")) - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
        await AvailableAsync(skuId, 1);
        var payment = (await PaymentViewAsync(admin, orderId)).GetProperty("payment");
        Assert.Equal(Cents(checkout, "totalCents"), Cents(payment, "amountCents")); // CHK-R11
        Assert.Equal("open", Text(payment, "status"));

        // Payment: Paid, the bought items leave the cart, the customer gets the confirmation by email and in the app (CHK-R12, CHK-R19).
        var paid = await PayAsync(ann, checkout);
        Assert.Equal(["pending_payment", "paid"], new[] { Text(Items(paid, "history")[^1], "fromStatus"), Text(Items(paid, "history")[^1], "toStatus") });
        Assert.Empty(Items(await ann.Http.GetJsonAsync("/api/cart"), "lines"));
        Assert.Contains(number, (await MailAsync(ann, $"Order {number} is confirmed")).Text);
        Assert.Contains(number, Text(await NotificationAsync(ann, "order.confirmed"), "body"));
        Assert.Equal("succeeded", Text((await PaymentViewAsync(admin, orderId)).GetProperty("payment"), "status"));

        // Warehouse: the pack task appears, is started, the serial scanned and packing completed (ORD-R08). The order is Packing.
        var task = await PackTaskAsync(orderId);
        Assert.Equal("order", Text(task, "kind"));
        var (packed, shipment) = await PackAsync(warehouse, task, [serials[0]]);
        Assert.Equal("packed", Text(packed, "status"));
        await WaitForStatusAsync(ann, orderId, "packing");

        // The plan covers the scanned device from delivery on (WAR-R02, WAR-R03): the customer finds it by the serial.
        var warranty = await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}");
        Assert.Equal("pending_delivery", Text(warranty, "status"));
        Assert.Equal(orderId, Text(warranty, "orderId"));

        // Handover to the carrier (ORD-R09): Shipped, with the tracking number in the email and the notification.
        var handed = await HandOverAsync(warehouse, Id(shipment));
        var tracking = Text(handed, "trackingNumber");
        await WaitForStatusAsync(ann, orderId, "shipped");
        Assert.Contains(tracking, (await MailAsync(ann, $"Order {number} has shipped")).Text);
        await NotificationAsync(ann, "order.shipped", tracking);

        // The carrier's tracking moves the shipment to Delivered (ORD-R10): the order is Delivered, the customer is told, and the coverage starts (ORD-R11).
        await Fakes.TrackAsync(tracking, "TRANSIT");
        await Fakes.TrackAsync(tracking, "DELIVERED");
        var delivered = await WaitForStatusAsync(ann, orderId, "delivered");
        await MailAsync(ann, $"Order {number} was delivered");
        await NotificationAsync(ann, "order.delivered");
        var active = await ann.Http.GetJsonAsync($"/api/warranty/{serials[0]}");
        Assert.Equal("active", Text(active, "status"));
        Assert.InRange((DateTimeOffset.Parse(Text(active, "endsAt")) - DateTimeOffset.Parse(Text(active, "startsAt"))).TotalDays, 364, 366);

        // ORD-R04: every change is on record with its actor, in the order it happened.
        var history = Items(delivered, "history");
        Assert.Equal(["paid", "packing", "shipped", "delivered"], history.Select(h => Text(h, "toStatus")).SkipWhile(s => s != "paid"));
        Assert.All(history, h => Assert.False(string.IsNullOrEmpty(Text(h, "actorType"))));
    }

    [Fact]
    public async Task ExpressPurchaseIsChargedTheFeeAndShipsAsExpress() // CHK-R07, R08, R11, ORD-R09, LLD 03 §6.3 step 7, LLD 05 §6.2 step 2 (service from the order)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var ann = await LaunchFlow.BuyerAsync();
        var (_, skuId, serials) = await SerializedProductAsync(admin, 1, priceCents: 20_000);

        await SetLineAsync(ann, skuId, 1);
        var checkout = await CheckoutAsync(ann, shipping: "express");
        var fee = Cents(checkout, "shippingCents"); // whatever the admin set at this moment (the API test changes it), so only its meaning is asserted
        var order = await GetOrderAsync(ann, Text(checkout, "orderId"));
        var tax = Tax(20_000, Cents(order, "taxRateBp"));
        Assert.True(fee > 0, "Express is not free");
        Assert.Equal(20_000 + tax + fee, Cents(checkout, "totalCents")); // shipping is not taxed (CHK-R08)
        Assert.Equal("express", Text(order, "shippingOption"));
        Assert.Equal(fee, Cents(order, "shippingCents"));
        Assert.Equal(Cents(checkout, "totalCents"), Cents(order, "totalCents"));
        Assert.Equal(Cents(checkout, "totalCents"), Cents((await PaymentViewAsync(admin, Text(checkout, "orderId"))).GetProperty("payment"), "amountCents")); // the fee is charged

        await PayAsync(ann, checkout);
        var task = await PackTaskAsync(Text(checkout, "orderId"));
        Assert.Equal("express", Text(task, "shippingOption"));
        var (_, shipment) = await PackAsync(warehouse, task, [serials[0]]);
        Assert.Equal("express", Text(shipment, "service")); // ORD-R09: the service as ordered
    }

    [Fact]
    public async Task CheckoutOfMoreThanTheStockIsRefusedAndTheStockGoesToTheNextBuyer() // CHK-R18, CHK-R04, INV-R04, LLD 03 §5.4 SOLD_OUT, O-04
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (ann, bea) = (await LaunchFlow.BuyerAsync(), await LaunchFlow.BuyerAsync());
        var (_, sku) = await Shop.ProductAsync(admin, stock: 2);

        // The cart only flags the line (CHK-R18); the binding check is at checkout, which holds nothing when it fails.
        var cart = await SetLineAsync(ann, sku, 3);
        Assert.True(Assert.Single(Items(cart, "lines")).GetProperty("outOfStock").GetBoolean());
        await (await CheckoutRawAsync(ann)).ExpectErrorAsync(400, "SOLD_OUT");
        var stock = await AvailableAsync(sku, 2);
        Assert.Equal(0, Cents(stock, "reserved"));
        Assert.Equal(3, Assert.Single(Items(await ann.Http.GetJsonAsync("/api/cart"), "lines")).GetProperty("quantity").GetInt32()); // her cart is as she left it

        // Another buyer takes both units; the first is told sold out again for even one.
        await PendingOrderAsync(bea, sku, 2);
        await AvailableAsync(sku, 0);
        await SetLineAsync(ann, sku, 1);
        await (await CheckoutRawAsync(ann)).ExpectErrorAsync(400, "SOLD_OUT");
        await AvailableAsync(sku, 0);
    }

    [Fact]
    public async Task CheckoutOfASkuDeactivatedAfterItWasInTheCartIsRefusedUntilItIsActiveAgain() // CAT-R06 (inactive SKU is not sold), LLD 03 §5.1 GetCart (available = buyable), §5.4 SKU_NOT_BUYABLE
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await LaunchFlow.BuyerAsync();
        var (productId, sku) = await Shop.ProductAsync(admin);
        await SetLineAsync(ann, sku, 1);
        var adminSku = Items(await admin.Http.GetJsonAsync($"/api/admin/catalog/products/{productId}"), "skus").Single();

        var off = await admin.Http.PutJsonAsync($"/api/admin/catalog/skus/{sku}/active", new { active = false, version = adminSku.GetProperty("version") });
        await Poll.UntilAsync(() => ann.Http.GetJsonAsync("/api/cart"), c => !Assert.Single(Items(c, "lines")).GetProperty("available").GetBoolean(), "the cart to show the line as not available");
        await (await CheckoutRawAsync(ann)).ExpectErrorAsync(400, "SKU_NOT_BUYABLE");

        await admin.Http.PutJsonAsync($"/api/admin/catalog/skus/{sku}/active", new { active = true, version = off.GetProperty("version") });
        await Poll.UntilAsync(() => ann.Http.GetJsonAsync("/api/cart"), c => Assert.Single(Items(c, "lines")).GetProperty("available").GetBoolean(), "the cart to show the line as available again");
        Assert.Equal("pending_payment", Text(await GetOrderAsync(ann, Text(await CheckoutAsync(ann), "orderId")), "status")); // the cart was kept, so she buys it now
    }

    [Fact]
    public async Task ExpiredCouponIsRefusedAndTheSameCartChecksOutWithoutIt() // PRM-R02, LLD 03 §5.4 COUPON_EXPIRED, §6.2 step 4, O-01
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await LaunchFlow.BuyerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var now = DateTime.UtcNow;
        var coupon = await CouponAsync(admin, startsAt: now.AddDays(-2), expiresAt: now.AddDays(-1));
        await SetLineAsync(ann, sku, 1);

        await (await CheckoutRawAsync(ann, coupon: Text(coupon, "code"))).ExpectErrorAsync(400, "COUPON_EXPIRED");
        Assert.Single(Items(await ann.Http.GetJsonAsync("/api/cart"), "lines")); // the cart is untouched
        var checkout = await CheckoutAsync(ann);
        Assert.Equal(0, Cents(checkout, "discountCents"));
        Assert.Equal("pending_payment", Text(await GetOrderAsync(ann, Text(checkout, "orderId")), "status"));
    }

    [Fact]
    public async Task UsedUpCouponIsRefusedToTheNextCustomer() // PRM-R07, BI-04, LLD 03 §5.4 COUPON_LIMIT_REACHED, §6.8, O-05
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (ann, bea) = (await LaunchFlow.BuyerAsync(), await LaunchFlow.BuyerAsync());
        var (_, sku) = await Shop.ProductAsync(admin);
        var code = Text(await CouponAsync(admin, totalLimit: 1), "code");

        var checkout = await PendingOrderAsync(ann, sku, 1, code); // the only use is held, then consumed by the payment (CHK-R12)
        Assert.True(Cents(checkout, "discountCents") > 0);
        await PayAsync(ann, checkout);
        await SetLineAsync(bea, sku, 1);
        await (await CheckoutRawAsync(bea, coupon: code)).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");
        Assert.Equal(0, Cents(await CheckoutAsync(bea), "discountCents")); // without the coupon she can still buy
    }

    [Fact]
    public async Task AccountWithAnUnsettledOrderCannotBeDeletedUntilTheOrderIsCancelled() // ACC-R13, ACC-R06, LLD 06 §6.8, §5.3 UNSETTLED_ORDERS (ID-T13), LLD 03 §6.9 HasUnsettledOrders, O-20
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var ann = await LaunchFlow.BuyerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var orderId = Text(await PaidOrderAsync(ann, sku, 1), "id");
        await WaitForPackTaskAsync(orderId); // owner item: Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read (LLD 05 §6.1, F-02); waiting here keeps this test deterministic

        // A paid order is unsettled: the deletion is refused, and the customer is still signed in.
        await (await ann.Http.SendAsync(HttpMethod.Delete, "/api/me/account")).ExpectErrorAsync(400, "UNSETTLED_ORDERS");
        Assert.Single(Items(await ann.Http.GetJsonAsync("/api/orders"), "items"));

        // Once the order is cancelled nothing is unsettled: the account is deleted and the order keeps its amounts but loses the address (ACC-R06).
        var cancelled = await CancelAsync(ann, orderId);
        await ann.Http.DeleteAsync("/api/me/account");
        var kept = await Poll.UntilAsync(() => admin.Http.GetJsonAsync($"/api/admin/orders/{orderId}"), o => Text(o.GetProperty("shipTo"), "name") == "[deleted]", "the deleted account's order to lose its address");
        Assert.Equal(Cents(cancelled, "totalCents"), Cents(kept, "totalCents"));
        Assert.Equal(ann.Id.ToString(), Text(kept, "accountId"));
    }

    [Fact]
    public async Task DeliveredOrderBlocksAccountDeletionUntilTheReturnWindowEndsAndTheReviewStaysAsFormerCustomer() // ACC-R13 (14-day window), ACC-R06, REV-R08, O-21, LLD 08 §6.6
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var parcel = await DeliveredAsync();
        var order = await GetOrderAsync(parcel.Customer, parcel.OrderId);
        var productId = Text(Items(order, "lines")[0], "productId");
        var ann = LaunchFlow.Patient(parcel.Customer);
        await ReviewAsync(ann, productId, 4, "Works as described.");
        ann = LaunchFlow.Patient(await Users.GoogleCustomerAsync(parcel.Customer.Email)); // the same account signed in again: deletion needs a sign-in of the last 5 minutes (ID-06)

        // Delivered a moment ago: still within the 14-day return window, so deletion is refused.
        await (await ann.Http.SendAsync(HttpMethod.Delete, "/api/me/account")).ExpectErrorAsync(400, "UNSETTLED_ORDERS");

        // The window is over (the order's delivery date moved 15 days back): the account is deleted and the review stays, from "Former customer".
        await Db.BackdateAsync("bloom_order", "UPDATE orders SET delivered_at = now() - interval '15 days' WHERE id = $1", Guid.Parse(parcel.OrderId));
        await ann.Http.DeleteAsync("/api/me/account");
        var listed = await Poll.UntilAsync(
            () => Users.Anonymous().GetJsonAsync($"/api/catalog/products/{productId}/reviews"),
            r => Items(r, "reviews").Length == 1 && Text(Items(r, "reviews")[0], "authorDisplay") == "Former customer",
            "the review of the deleted account to show 'Former customer'");
        Assert.Equal("Works as described.", Text(Items(listed, "reviews")[0], "text"));
        Assert.Equal("[deleted]", Text((await admin.Http.GetJsonAsync($"/api/admin/orders/{parcel.OrderId}")).GetProperty("shipTo"), "name"));
    }

    [Fact]
    public async Task DeliveredCustomerReviewsTheProductEditsItSupportHidesItAndTheCustomerDeletesIt() // REV-R01, R03, R04, R05, R06, R07, LLD 08 §5.1 UpsertMyReview, DeleteMyReview, ListReviews, HideReview, UnhideReview, §6.5, C-09, C-10, C-11
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        var parcel = await DeliveredAsync();
        var ann = LaunchFlow.Patient(parcel.Customer);
        var productId = Text(Items(await GetOrderAsync(ann, parcel.OrderId), "lines")[0], "productId");
        var reviews = $"/api/catalog/products/{productId}/reviews";
        var shopper = Users.Anonymous();

        // The delivery (a message) makes the customer a verified buyer (REV-R01); the review is visible at once (REV-R05) and moves the product's rating (REV-R07).
        var review = await ReviewAsync(ann, productId, 5, "Excellent.");
        Assert.Equal(5, review.GetProperty("rating").GetInt32());
        Assert.False(string.IsNullOrEmpty(Text(review, "authorDisplay")));
        Assert.NotEqual("Former customer", Text(review, "authorDisplay"));
        var listed = await shopper.GetJsonAsync(reviews);
        Assert.Equal(review.GetProperty("id").GetString(), Text(Assert.Single(Items(listed, "reviews")), "id"));
        Assert.False(listed.TryGetProperty("myReview", out _)); // an anonymous visitor has none
        Assert.Equal(Text(review, "id"), Text((await ann.Http.GetJsonAsync(reviews)).GetProperty("myReview"), "id"));
        await RatingAsync(productId, 5.0, 1);

        // REV-R03: one per product; a second create is a conflict, and an edit needs the current version (edit with a stale one is a conflict too).
        await (await ann.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{productId}", new { rating = 1 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var edited = await ann.Http.PutJsonAsync($"/api/reviews/{productId}", new { rating = 3, text = "Fine after a month.", version = review.GetProperty("version") });
        Assert.Equal(3, edited.GetProperty("rating").GetInt32());
        Assert.True(Cents(edited, "version") > Cents(review, "version"));
        await (await ann.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{productId}", new { rating = 2, version = review.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var same = await ann.Http.PutJsonAsync($"/api/reviews/{productId}", new { rating = 3, text = "Fine after a month.", version = edited.GetProperty("version") });
        Assert.Equal(Cents(edited, "version"), Cents(same, "version")); // identical: nothing written (LLD 08 §5.1)
        await RatingAsync(productId, 3.0, 1);

        // REV-R06: Support hides it; it no longer counts or shows, and the author still sees it as theirs.
        var hidden = await support.Http.PostJsonAsync($"/api/admin/catalog/reviews/{Text(edited, "id")}/hide", new { reason = "abusive e2e" });
        Assert.Equal("hidden", Text(hidden, "status"));
        Assert.Equal(support.Id.ToString(), Text(hidden, "hiddenBy"));
        await RatingAsync(productId, 0, 0);
        Assert.Empty(Items(await Poll.UntilAsync(() => shopper.GetJsonAsync(reviews), r => Items(r, "reviews").Length == 0, "the hidden review to leave the public list"), "reviews"));
        Assert.Equal(Text(edited, "id"), Text((await ann.Http.GetJsonAsync(reviews)).GetProperty("myReview"), "id"));
        var unhidden = await support.Http.PostJsonAsync($"/api/admin/catalog/reviews/{Text(edited, "id")}/unhide", new { reason = "restored e2e" });
        Assert.Equal("visible", Text(unhidden, "status"));
        await RatingAsync(productId, 3.0, 1);

        // REV-R03: the author deletes it, the product's rating follows, and a new review may be written later.
        await ann.Http.DeleteAsync($"/api/reviews/{productId}");
        await RatingAsync(productId, 0, 0);
        Assert.Empty(Items(await shopper.GetJsonAsync(reviews), "reviews"));
        await (await ann.Http.SendAsync(HttpMethod.Delete, $"/api/reviews/{productId}")).ExpectErrorAsync(404, "NOT_FOUND");
        Assert.Equal(4, (await ReviewAsync(ann, productId, 4, "Back again.")).GetProperty("rating").GetInt32());
    }

    /// <summary>Writes the review once the delivery message has made the customer a verified buyer (until then <c>NOT_VERIFIED_BUYER</c>, 403).</summary>
    private static async Task<JsonElement> ReviewAsync(Customer customer, string productId, int rating, string text)
    {
        var (status, body) = await Poll.UntilAsync(
            async () =>
            {
                using var response = await customer.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{productId}", new { rating, text });
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            },
            r => r.Item1 != 403,
            $"customer {customer.Id} to be a verified buyer of product {productId}");
        Assert.True(status is >= 200 and < 300, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>The storefront's average and count for the product, once they are what the test expects (the aggregates change in the review's transaction, the cache is dropped on write).</summary>
    private static async Task RatingAsync(string productId, double average, int count) =>
        await Poll.UntilAsync(
            () => Users.Anonymous().GetJsonAsync($"/api/catalog/products/{productId}"),
            p => Cents(p, "ratingCount") == count && Math.Abs((p.TryGetProperty("ratingAverage", out var a) ? a.GetDouble() : 0) - average) < 0.001, // proto3 JSON leaves out a zero
            $"product {productId} to have {count} rating(s) averaging {average}");
}
