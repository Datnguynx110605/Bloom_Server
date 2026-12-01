using System.Net;
using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Cart, checkout, orders, coupons and checkout settings through the gateway (LLD 03 §5 and §11; LLD 07 §5.1; product rules CHK, ORD, PRM). Every test makes its own customers,
/// products and coupons with a unique suffix, so the suite can run twice on one stack. The checkout policy allows a burst of 3 per user, so a test keeps to 3 checkouts per customer.
///
/// The one test that changes global state is <see cref="ExpressFeeIsSetByAdminAndChargedAtCheckout"/>: it sets the express fee, puts the original back in a <c>finally</c>, and is
/// the only test of this class that checks an express price. No other test here asserts a number that depends on the fee, so the class needs no xUnit collection.
///
/// Not reachable black-box, so not tested here:
/// - Launch checkout (<c>MIXED_LAUNCH_ORDER</c>, <c>PASS_*</c>, <c>LIMIT_EXCEEDED</c>, <c>COUPON_NOT_APPLICABLE</c> on a launch order, O-10, O-11, O-16) and the pre-order <c>awaiting_stock</c> cancel: the launch flow tests.
/// - Sweeps and clocks (O-03, O-08 expiry after 15 min, O-09 late payment, <c>CHECKOUT_CLOSED</c>, which needs a resumed checkout past its deadline): the flow tests (Task 10).
/// - Cancellation once packing started or shipped (O-13, O-14, O-15: <c>CANCEL_NOT_ALLOWED</c> for packing, <c>ALREADY_SHIPPED</c>), delivery and returns (O-19): they need fulfillment events, the flow tests.
///   Here <c>CANCEL_NOT_ALLOWED</c> is proved for statuses that never allow a cancel (pending payment, already cancelled).
/// - <c>HasUnsettledOrders</c> and the anonymization of an account's orders (O-20, O-21): internal gRPC and messages. <c>UNSETTLED_ORDERS</c> is Task 10 (ruling R7).
/// - <c>SKU_NOT_BUYABLE</c> at checkout (an item archived after it was put in the cart) is the same refusal the cart gives for an unpublished SKU, which is tested.
/// - The stuck-saga monitor and the metrics of LLD 03 §10.
/// </summary>
public sealed class OrderApiTests
{
    // ---- (b) no token, (c) wrong kind of caller ----

    private static readonly (string Method, string Path)[] CustomerRoutes =
    [
        ("GET", "/api/cart"),
        ("PUT", "/api/cart/lines"),
        ("DELETE", "/api/cart/lines/1?version=0"),
        ("POST", "/api/checkout"),
        ("GET", "/api/orders"),
        ("GET", "/api/orders/{id}"),
        ("POST", "/api/orders/{id}/cancel"),
    ];

    /// <summary>Staff routes of LLD 07 §5.1, with the group that decides who may call them.</summary>
    private static readonly (string Group, string Method, string Path)[] StaffRoutes =
    [
        ("orders", "GET", "/api/admin/orders"),
        ("orders", "GET", "/api/admin/orders/{id}"),
        ("orders", "POST", "/api/admin/orders/{id}/cancel"),
        ("coupons", "GET", "/api/admin/coupons"),
        ("coupons", "POST", "/api/admin/coupons"),
        ("coupons", "PUT", "/api/admin/coupons/{id}"),
        ("coupons", "POST", "/api/admin/coupons/{id}/deactivate"),
        ("settings", "GET", "/api/admin/settings/checkout"),
        ("settings", "PUT", "/api/admin/settings/checkout/express-fee"),
    ];

    public static IEnumerable<object[]> CustomerRouteRows => CustomerRoutes.Select(r => new object[] { r.Method, r.Path });

    public static IEnumerable<object[]> StaffRouteRows => StaffRoutes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(CustomerRouteRows))]
    [MemberData(nameof(StaffRouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(CustomerRouteRows))]
    public async Task StaffCannotUseCustomerRoutes(string method, string path) // LLD 07 §5.1: cart, checkout and orders are for customers
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [MemberData(nameof(StaffRouteRows))]
    public async Task CustomerCannotUseStaffRoutes(string method, string path) // LLD 07 §5.1
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("warehouse")]
    [InlineData("catalog_manager")]
    [InlineData("support")]
    public async Task StaffRolesReachOnlyTheirOwnGroups(string role) // LLD 07 §5.1: orders Support and Admin, coupons Catalog manager and Admin, settings Admin only
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        var allowed = role switch { "support" => "orders", "catalog_manager" => "coupons", _ => "" };
        foreach (var (group, method, path) in StaffRoutes)
        {
            using var response = await staff.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
            if (group != allowed) await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
            else if (method == "GET" && !path.Contains("{id}")) Assert.True(response.IsSuccessStatusCode, $"{role} on {path}: {(int)response.StatusCode}");
            else Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode); // past the role check: an unknown id or a bad body, not a refusal
        }
    }

    // ---- cart (CHK-R02, CHK-R03, CHK-R18, LLD 03 §5.1) ----

    [Fact]
    public async Task CartAddsReplacesAndRemovesLines() // CHK-R02, CHK-R18, LLD 03 §5.1 GetCart, UpsertCartLine, RemoveCartLine
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 15_000);
        var (_, scarce) = await Shop.ProductAsync(admin, priceCents: 8_000, stock: 1);

        var empty = await customer.Http.GetJsonAsync("/api/cart");
        Assert.Equal(0, Cents(empty, "version")); // no cart is version 0 with no lines
        Assert.Empty(Items(empty, "lines"));

        var cart = await SetLineAsync(customer, sku, 2);
        Assert.Equal(1, Cents(cart, "version"));
        var line = Assert.Single(Items(cart, "lines"));
        Assert.Equal(1, line.GetProperty("lineNo").GetInt32());
        Assert.Equal("product", Text(line, "kind"));
        Assert.Equal(sku.ToString(), Text(line, "skuId"));
        Assert.Equal(2, line.GetProperty("quantity").GetInt32());
        Assert.Equal(15_000, Cents(line, "priceCents")); // the current catalog price
        Assert.False(string.IsNullOrEmpty(Text(line, "name")));
        Assert.True(line.GetProperty("available").GetBoolean());

        cart = await SetLineAsync(customer, sku, 3); // quantity is absolute, not added
        Assert.Equal(2, Cents(cart, "version"));
        Assert.Equal(3, Assert.Single(Items(cart, "lines")).GetProperty("quantity").GetInt32());

        cart = await SetLineAsync(customer, scarce, 2); // CHK-R18: more than the stock only flags the line
        var lines = Items(cart, "lines");
        Assert.Equal(2, lines.Length);
        Assert.Equal(2, lines[1].GetProperty("lineNo").GetInt32());
        Assert.True(lines[1].GetProperty("outOfStock").GetBoolean());
        Assert.False(lines[0].TryGetProperty("outOfStock", out var first) && first.GetBoolean());
        Assert.Equal(cart.GetRawText(), (await customer.Http.GetJsonAsync("/api/cart")).GetRawText());

        var removed = await customer.Http.DeleteAsync($"/api/cart/lines/2?version={Cents(cart, "version")}");
        Assert.Equal(4, Cents(removed, "version"));
        Assert.Equal(sku.ToString(), Text(Assert.Single(Items(removed, "lines")), "skuId"));

        var cleared = await SetLineAsync(customer, sku, 0); // quantity 0 removes
        Assert.Equal(5, Cents(cleared, "version"));
        Assert.Empty(Items(cleared, "lines"));
    }

    [Fact]
    public async Task CartRejectsBadInputAndItemsThatCannotBeBought() // CHK-R03, LLD 03 §5.1, §5.4 VALIDATION_FAILED, QUANTITY_LIMIT, SKU_NOT_BUYABLE, LAUNCH_ITEMS_IN_CART, CONCURRENCY_CONFLICT, NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var (_, draft) = await Shop.ProductAsync(admin, publish: false);
        var (_, _, launchSku) = await Shop.LaunchAsync(admin, allocation: 5, purchaseLimit: 2, stock: 5, opensIn: TimeSpan.FromHours(1), admissionRate: 10);

        async Task<HttpResponseMessage> Put(object body) => await customer.Http.SendAsync(HttpMethod.Put, "/api/cart/lines", body);

        // VALIDATION_FAILED names the field.
        await (await Put(new { kind = "bogus", skuId = sku, quantity = 1, version = 0 })).ExpectValidationAsync("kind");
        await (await Put(new { kind = "product", skuId = "not-a-uuid", quantity = 1, version = 0 })).ExpectValidationAsync("sku_id");
        await (await Put(new { kind = "product", skuId = sku, quantity = -1, version = 0 })).ExpectValidationAsync("quantity");
        await (await Put(new { kind = "product", skuId = sku, quantity = 1, version = -1 })).ExpectValidationAsync("version");
        await (await Put(new { kind = "warranty_plan", skuId = sku, quantity = 1, version = 0 })).ExpectValidationAsync("parent_line_no"); // a plan needs its device
        await (await Put(new { kind = "product", skuId = sku, quantity = 1, parentLineNo = 1, version = 0 })).ExpectValidationAsync("parent_line_no"); // a product has none

        // CHK-R03: at most 10 units on a regular product line.
        await (await Put(new { kind = "product", skuId = sku, quantity = 11, version = 0 })).ExpectErrorAsync(400, "QUANTITY_LIMIT");
        await (await Put(new { kind = "product", skuId = sku, quantity = 1, version = 7 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT"); // an invented version

        var cart = await SetLineAsync(customer, sku, 10); // exactly 10 is allowed
        Assert.Equal(1, Cents(cart, "version"));
        await (await Put(new { kind = "product", skuId = sku, quantity = 1, version = 0 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT"); // a cart exists now, so 0 is stale

        // The item cannot be bought: an unpublished SKU; a launch SKU is bought through its launch (LCH-R13).
        await (await Put(new { kind = "product", skuId = draft, quantity = 1, version = 1 })).ExpectErrorAsync(400, "SKU_NOT_BUYABLE");
        // The catalog learns that the SKU belongs to a launch from a message, so it is refused as not buyable until then.
        await Poll.UntilAsync(
            async () => await ReasonAsync(await Put(new { kind = "product", skuId = launchSku, quantity = 1, version = 1 })),
            reason => reason == "LAUNCH_ITEMS_IN_CART",
            "the catalog to know the launch SKU");
        Assert.Equal(1, Cents(await customer.Http.GetJsonAsync("/api/cart"), "version")); // the refusals changed nothing

        // RemoveCartLine: VALIDATION_FAILED, NOT_FOUND, a stale version.
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/cart/lines/1?version=-1")).ExpectValidationAsync("version");
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/cart/lines/9?version=1")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/cart/lines/1?version=5")).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        Assert.Single(Items(await customer.Http.GetJsonAsync("/api/cart"), "lines"));
    }

    [Fact]
    public async Task CartWarrantyPlansFollowTheirDevice() // CAT-R07, WAR-R01, O-18, LLD 03 §5.1 UpsertCartLine, §5.4 WARRANTY_NOT_ELIGIBLE, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (deviceProduct, device) = await Shop.ProductAsync(admin, priceCents: 90_000);
        var (_, other) = await Shop.ProductAsync(admin, priceCents: 5_000);
        var plan = await PlanSkuAsync(admin, deviceProduct);

        await SetLineAsync(customer, device, 2); // line 1
        var cart = await SetLineAsync(customer, plan, 1, "warranty_plan", parentLineNo: 1);
        var planLine = Items(cart, "lines")[1];
        Assert.Equal(2, planLine.GetProperty("lineNo").GetInt32());
        Assert.Equal("warranty_plan", Text(planLine, "kind"));
        Assert.Equal(1, planLine.GetProperty("parentLineNo").GetInt32());
        Assert.Equal(12_900, Cents(planLine, "priceCents"));

        // More plans than devices: 3 plans on 2 devices.
        await (await TrySetLineAsync(customer, plan, 3, "warranty_plan", 1)).ExpectErrorAsync(400, "WARRANTY_NOT_ELIGIBLE");
        // A device cannot go below the quantity of its plans.
        await SetLineAsync(customer, plan, 2, "warranty_plan", 1);
        await (await TrySetLineAsync(customer, device, 1)).ExpectErrorAsync(400, "WARRANTY_NOT_ELIGIBLE");
        // A plan on a device it does not cover (line 3), and on a line the cart does not have.
        await SetLineAsync(customer, other, 1); // line 3
        await (await TrySetLineAsync(customer, plan, 1, "warranty_plan", 3)).ExpectErrorAsync(400, "WARRANTY_NOT_ELIGIBLE");
        await (await TrySetLineAsync(customer, plan, 1, "warranty_plan", 9)).ExpectValidationAsync("parent_line_no");
        await (await TrySetLineAsync(customer, plan, 1, "product")).ExpectValidationAsync("kind"); // the SKU is a warranty plan

        // Removing a device removes its plans.
        var version = Cents(await customer.Http.GetJsonAsync("/api/cart"), "version");
        var left = await customer.Http.DeleteAsync($"/api/cart/lines/1?version={version}");
        Assert.Equal(other.ToString(), Text(Assert.Single(Items(left, "lines")), "skuId"));
    }

    // ---- checkout start (CHK-R04 to CHK-R08, CHK-R20, O-01, O-02, O-04, 00-reliability §7.4) ----

    [Fact]
    public async Task CheckoutStartsAPendingOrderWithLockedAmountsAndReplaysByKey() // O-01, O-02, CHK-R04, CHK-R05, CHK-R08, CHK-R15, OR-05, OR-06
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 19_900, stock: 3);
        await SetLineAsync(customer, sku, 2);
        var key = Guid.NewGuid();

        var checkout = await CheckoutAsync(customer, key);
        var orderId = checkout.GetProperty("orderId").GetString()!;
        Assert.False(string.IsNullOrEmpty(Text(checkout, "number")));
        Assert.StartsWith("https://checkout.stripe.test/", Text(checkout, "paymentUrl"));
        var deadline = DateTimeOffset.Parse(Text(checkout, "deadlineAt"));
        Assert.InRange(deadline - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16)); // CHK-R05: 15 minutes

        var order = await GetOrderAsync(customer, orderId);
        var bp = Cents(order, "taxRateBp");
        var tax = Tax(39_800, bp);
        Assert.Equal(39_800, Cents(checkout, "subtotalCents"));
        Assert.Equal(0, Cents(checkout, "discountCents"));
        Assert.Equal(tax, Cents(checkout, "taxCents"));
        Assert.Equal(0, Cents(checkout, "shippingCents")); // CHK-R07: standard is free
        Assert.Equal(39_800 + tax, Cents(checkout, "totalCents"));

        Assert.Equal("pending_payment", Text(order, "status"));
        Assert.Equal("regular", Text(order, "kind"));
        Assert.Equal("standard", Text(order, "shippingOption"));
        Assert.Equal(customer.Id.ToString(), Text(order, "accountId"));
        Assert.Equal(Text(checkout, "number"), Text(order, "number"));
        Assert.Equal("E2E Buyer", Text(order.GetProperty("shipTo"), "name"));
        Assert.Equal("CA", Text(order.GetProperty("shipTo"), "state"));
        var line = Assert.Single(Items(order, "lines"));
        Assert.Equal(sku.ToString(), Text(line, "skuId"));
        Assert.Equal(2, line.GetProperty("quantity").GetInt32());
        Assert.Equal(19_900, Cents(line, "unitPriceCents"));
        Assert.Equal(tax, Cents(line, "taxCents"));
        Assert.Equal(39_800 + tax, Cents(line, "paidCents")); // CHK-R15: gross - discount + tax
        var last = Items(order, "history")[^1];
        Assert.Equal("pending_payment", Text(last, "toStatus"));
        Assert.Equal("customer", Text(last, "actorType")); // ORD-R04

        // O-02: the same key again is the same order and the same payment page, with no second hold.
        var again = await CheckoutAsync(customer, key);
        Assert.Equal(checkout.GetRawText(), again.GetRawText());
        Assert.Single(Items(await customer.Http.GetJsonAsync("/api/orders"), "items"));
    }

    [Fact]
    public async Task CheckoutSoldOutIsStoredOnTheKey() // O-04, INV-R04, LLD 03 §5.4 SOLD_OUT, 00-reliability §7.4
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var first = await Users.GoogleCustomerAsync();
        var second = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 2);
        await PendingOrderAsync(first, sku, 2); // holds both units
        await SetLineAsync(second, sku, 1);

        var key = Guid.NewGuid();
        await (await CheckoutRawAsync(second, key)).ExpectErrorAsync(400, "SOLD_OUT");
        await (await CheckoutRawAsync(second, key)).ExpectErrorAsync(400, "SOLD_OUT"); // the answer is stored on the key
        var cancelled = Assert.Single(Items(await second.Http.GetJsonAsync("/api/orders"), "items"));
        Assert.Equal("cancelled", Text(cancelled, "status"));
    }

    [Fact]
    public async Task CheckoutRefusesAnEmptyCartAndATotalBelowFiftyCents() // CHK-R20, LLD 03 §5.4 CART_EMPTY, ORDER_TOTAL_TOO_LOW
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        await (await CheckoutRawAsync(customer)).ExpectErrorAsync(400, "CART_EMPTY");

        var (_, cheap) = await Shop.ProductAsync(admin, priceCents: 10);
        await SetLineAsync(customer, cheap, 1);
        await (await CheckoutRawAsync(customer)).ExpectErrorAsync(400, "ORDER_TOTAL_TOO_LOW"); // 10 cents plus tax is below the card processor's minimum
    }

    [Fact]
    public async Task CheckoutRequiresAValidIdempotencyKey() // 00-reliability §8, LLD 03 §5.4 IDEMPOTENCY_KEY_REQUIRED, IDEMPOTENCY_KEY_INVALID
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        var body = new { cart = new { }, shipTo = Address(), shippingOption = "standard" };
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/checkout", body)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REQUIRED");
        var invalid = new Dictionary<string, string> { ["Idempotency-Key"] = "not-a-uuid" };
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/checkout", body, headers: invalid)).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_INVALID");
    }

    [Fact]
    public async Task SameKeyWithAnotherBodyIsRefused() // 00-reliability §7.4, LLD 03 §5.4 IDEMPOTENCY_KEY_REUSED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        await SetLineAsync(customer, sku, 1);
        var key = Guid.NewGuid();

        var checkout = await CheckoutAsync(customer, key);
        await (await CheckoutRawAsync(customer, key, shipping: "express")).ExpectErrorAsync(400, "IDEMPOTENCY_KEY_REUSED");
        Assert.Equal(Text(checkout, "orderId"), Text(await CheckoutAsync(customer, key), "orderId")); // the first request is still the one the key means
    }

    [Theory]
    [InlineData("shipping", "VALIDATION_FAILED", "shipping_option")]
    [InlineData("source", "VALIDATION_FAILED", "source")]
    [InlineData("coupon", "VALIDATION_FAILED", "coupon_code")]
    [InlineData("name", "ADDRESS_INVALID", "name")]
    [InlineData("lines-none", "ADDRESS_INVALID", "lines")]
    [InlineData("lines-three", "ADDRESS_INVALID", "lines")]
    [InlineData("city", "ADDRESS_INVALID", "city")]
    [InlineData("state", "ADDRESS_INVALID", "state")]
    [InlineData("zip", "ADDRESS_INVALID", "zip")]
    [InlineData("phone", "ADDRESS_INVALID", "phone")]
    public async Task CheckoutRejectsBadInput(string what, string reason, string field) // CHK-R06, LLD 03 §5.4 ADDRESS_INVALID, VALIDATION_FAILED, §9
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        var body = new Dictionary<string, object> { ["cart"] = new { }, ["shipTo"] = Address(), ["shippingOption"] = "standard" };
        switch (what)
        {
            case "shipping": body["shippingOption"] = "overnight"; break;
            case "source": body.Remove("cart"); break;
            case "coupon": body["couponCode"] = "x"; break; // 3 to 32 characters
            case "name": body["shipTo"] = Address(name: "  "); break;
            case "lines-none": body["shipTo"] = Address(lines: []); break;
            case "lines-three": body["shipTo"] = Address(lines: ["1 A St", "2 B St", "3 C St"]); break;
            case "city": body["shipTo"] = Address(city: new string('c', 101)); break;
            case "state": body["shipTo"] = Address(state: "ZZ"); break;
            case "zip": body["shipTo"] = Address(zip: "1234"); break;
            case "phone": body["shipTo"] = Address(phone: "4155550100"); break; // E.164 starts with +
            default: throw new ArgumentOutOfRangeException(nameof(what));
        }

        var info = await (await customer.Http.SendAsync(HttpMethod.Post, "/api/checkout", body, Guid.NewGuid())).ExpectErrorAsync(400, reason);
        Assert.Equal(field, info.GetProperty("metadata").GetProperty("field").GetString());
    }

    [Fact]
    public async Task FourthCheckoutInAFewSecondsIsRateLimited() // G-07c, LLD 07 §4.2 the checkout policy: burst 3
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync(); // a customer client does not wait out a 429
        for (var attempt = 1; attempt <= 3; attempt++)
            await (await CheckoutRawAsync(customer)).ExpectErrorAsync(400, "CART_EMPTY");

        var limited = await CheckoutRawAsync(customer);
        Assert.NotNull(limited.Headers.RetryAfter);
        await limited.ExpectGatewayErrorAsync(429, "RATE_LIMITED");
    }

    [Fact]
    public async Task ExpressFeeIsSetByAdminAndChargedAtCheckout() // CHK-R07, LLD 03 §5.1 GetCheckoutSettings, SetExpressFee, §5.4 VALIDATION_FAILED, CONCURRENCY_CONFLICT
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 10_000);
        await SetLineAsync(customer, sku, 1);
        var original = await admin.Http.GetJsonAsync("/api/admin/settings/checkout");
        long fee = Cents(original, "expressFeeCents") == 1_234 ? 1_235 : 1_234;
        try
        {
            var updated = await admin.Http.PutJsonAsync("/api/admin/settings/checkout/express-fee", new { expressFeeCents = fee, version = Cents(original, "version") });
            Assert.Equal(fee, Cents(updated, "expressFeeCents"));
            Assert.Equal(Cents(original, "version") + 1, Cents(updated, "version"));
            Assert.Equal(admin.Id.ToString(), Text(updated, "updatedBy"));
            Assert.False(string.IsNullOrEmpty(Text(updated, "updatedAt")));
            Assert.Equal(updated.GetRawText(), (await admin.Http.GetJsonAsync("/api/admin/settings/checkout")).GetRawText());

            await (await admin.Http.SendAsync(HttpMethod.Put, "/api/admin/settings/checkout/express-fee", new { expressFeeCents = 5, version = Cents(original, "version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
            await (await admin.Http.SendAsync(HttpMethod.Put, "/api/admin/settings/checkout/express-fee", new { expressFeeCents = -1, version = Cents(updated, "version") })).ExpectValidationAsync("express_fee_cents");

            var express = await CheckoutAsync(customer, shipping: "express");
            Assert.Equal(fee, Cents(express, "shippingCents"));
            Assert.Equal(Cents(express, "subtotalCents") + Cents(express, "taxCents") + fee, Cents(express, "totalCents")); // shipping is not taxed (CHK-R08)
            Assert.Equal("express", Text(await GetOrderAsync(customer, Text(express, "orderId")), "shippingOption"));
        }
        finally
        {
            var current = await admin.Http.GetJsonAsync("/api/admin/settings/checkout");
            await admin.Http.PutJsonAsync("/api/admin/settings/checkout/express-fee", new { expressFeeCents = Cents(original, "expressFeeCents"), version = Cents(current, "version") });
        }
    }

    // ---- pricing and coupons at checkout (PRM-R04 to PRM-R13, CHK-R08, CHK-R15, O-06, O-07) ----

    [Fact]
    public async Task TaxIsRoundedHalfUpOnTheLine() // O-07, CHK-R08: at 8.25 % a 200-cent line has 16.5 cents of tax, which rounds to 17
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 200);

        var checkout = await PendingOrderAsync(customer, sku);
        var bp = Cents(await GetOrderAsync(customer, Text(checkout, "orderId")), "taxRateBp");
        Assert.Equal(825, bp); // the configured rate (appsettings Order:TaxRateBasisPoints): it makes 200 cents exactly half a cent
        Assert.Equal(17, Cents(checkout, "taxCents")); // 16.5 rounds up; banker's rounding would give 16
        Assert.Equal((200 * bp + 5_000) / 10_000, Cents(checkout, "taxCents"));
        Assert.Equal(200 + Cents(checkout, "taxCents"), Cents(checkout, "totalCents"));
    }

    [Fact]
    public async Task FixedCouponIsSplitAcrossLinesToTheExactCent() // O-06, PRM-R05, PRM-R06, CHK-R15, OR-05: 500 over 333, 333 and 334 cents
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var skus = new[] { (await Shop.ProductAsync(admin, priceCents: 333)).SkuId, (await Shop.ProductAsync(admin, priceCents: 333)).SkuId, (await Shop.ProductAsync(admin, priceCents: 334)).SkuId };
        var coupon = await CouponAsync(admin, type: "fixed", value: 500);
        foreach (var sku in skus) await SetLineAsync(customer, sku, 1);

        var checkout = await CheckoutAsync(customer, coupon: Text(coupon, "code"));
        var order = await GetOrderAsync(customer, Text(checkout, "orderId"));
        var bp = Cents(order, "taxRateBp");
        var lines = Items(order, "lines");
        // floor shares 166, 166, 167 leave one cent: it goes to the first of the two largest remainders (.5), the lower line number.
        long[] discounts = [167, 166, 167];
        long[] gross = [333, 333, 334];
        Assert.Equal(discounts, lines.Select(l => Cents(l, "discountCents")));
        Assert.Equal(gross.Zip(discounts, (g, d) => g - d + Tax(g - d, bp)), lines.Select(l => Cents(l, "paidCents")));
        Assert.Equal(1_000, Cents(checkout, "subtotalCents"));
        Assert.Equal(500, Cents(checkout, "discountCents"));
        Assert.Equal(lines.Sum(l => Cents(l, "paidCents")), Cents(checkout, "totalCents")); // OR-05: the lines add up to the total
        Assert.Equal(lines.Sum(l => Cents(l, "taxCents")), Cents(checkout, "taxCents"));
    }

    [Fact]
    public async Task PercentCouponIsCaseInsensitiveAndNeverDiscountsPlansOrTax() // PRM-R12, PRM-R04, CHK-R08
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (deviceProduct, device) = await Shop.ProductAsync(admin, priceCents: 20_000);
        var plan = await PlanSkuAsync(admin, deviceProduct, 12_900);
        var code = "e2e-" + Users.UniqueSuffix(); // created lower case, applied upper case
        var coupon = await CouponAsync(admin, code, value: 10);
        Assert.Equal(code, Text(coupon, "code")); // the code is kept as entered
        await SetLineAsync(customer, device, 1);
        await SetLineAsync(customer, plan, 1, "warranty_plan", parentLineNo: 1);

        var checkout = await CheckoutAsync(customer, coupon: code.ToUpperInvariant());
        var order = await GetOrderAsync(customer, Text(checkout, "orderId"));
        var tax = Tax(18_000, Cents(order, "taxRateBp"));
        var lines = Items(order, "lines");
        Assert.Equal(2_000, Cents(lines[0], "discountCents")); // 10 % of the device only
        Assert.Equal(tax, Cents(lines[0], "taxCents")); // tax is on the price after the discount
        Assert.Equal("warranty_plan", Text(lines[1], "kind"));
        Assert.Equal(0, Cents(lines[1], "discountCents"));
        Assert.Equal(0, Cents(lines[1], "taxCents")); // plans are not taxed
        Assert.Equal(12_900, Cents(lines[1], "paidCents"));
        Assert.Equal(1, lines[1].GetProperty("parentLineNo").GetInt32());
        Assert.Equal(12, lines[1].GetProperty("coverageMonths").GetInt32());
        Assert.Equal(32_900, Cents(checkout, "subtotalCents"));
        Assert.Equal(2_000, Cents(checkout, "discountCents"));
        Assert.Equal(18_000 + tax + 12_900, Cents(checkout, "totalCents"));
    }

    [Fact]
    public async Task SelectedScopeCouponDiscountsOnlyItsProductsAndCategories() // PRM-R02, PRM-R04, PRM-R06
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (productA, skuA) = await Shop.ProductAsync(admin, priceCents: 20_000);
        var (_, skuB) = await Shop.ProductAsync(admin, priceCents: 10_000);
        var categoryOfA = Text(await admin.Http.GetJsonAsync($"/api/admin/catalog/products/{productA}"), "categoryId");
        await SetLineAsync(customer, skuA, 1);
        await SetLineAsync(customer, skuB, 1);

        var byProduct = await CouponAsync(admin, value: 50, scope: "selected", items: [("product", productA.ToString())]);
        var first = await GetOrderAsync(customer, Text(await CheckoutAsync(customer, coupon: Text(byProduct, "code")), "orderId"));
        Assert.Equal([10_000L, 0L], Items(first, "lines").Select(l => Cents(l, "discountCents"))); // only product A

        var byCategory = await CouponAsync(admin, value: 10, scope: "selected", items: [("category", categoryOfA)]);
        var second = await GetOrderAsync(customer, Text(await CheckoutAsync(customer, coupon: Text(byCategory, "code")), "orderId"));
        Assert.Equal([2_000L, 1_000L], Items(second, "lines").Select(l => Cents(l, "discountCents"))); // both products are in the category
    }

    [Theory]
    [InlineData("not-found", "COUPON_NOT_FOUND")]
    [InlineData("inactive", "COUPON_INACTIVE")]
    [InlineData("not-started", "COUPON_NOT_STARTED")]
    [InlineData("expired", "COUPON_EXPIRED")]
    [InlineData("min-spend", "COUPON_MIN_SPEND")]
    [InlineData("not-applicable", "COUPON_NOT_APPLICABLE")]
    public async Task CheckoutRefusesACouponThatCannotApply(string what, string reason) // PRM-R02, PRM-R11, PRM-R13, LLD 03 §5.4 COUPON_*
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, priceCents: 19_900);
        var (other, _) = await Shop.ProductAsync(admin);
        var now = DateTime.UtcNow;
        JsonElement? coupon = what switch
        {
            "not-found" => null,
            "not-started" => await CouponAsync(admin, startsAt: now.AddDays(1), expiresAt: now.AddDays(2)),
            "expired" => await CouponAsync(admin, startsAt: now.AddDays(-2), expiresAt: now.AddDays(-1)),
            "min-spend" => await CouponAsync(admin, minSpendCents: 1_000_000),
            "not-applicable" => await CouponAsync(admin, scope: "selected", items: [("product", other.ToString())]),
            _ => await CouponAsync(admin),
        };
        if (what == "inactive") await admin.Http.PostJsonAsync($"/api/admin/coupons/{Id(coupon!.Value)}/deactivate", new { version = coupon.Value.GetProperty("version") });
        await SetLineAsync(customer, sku, 1);

        await (await CheckoutRawAsync(customer, coupon: coupon is { } c ? Text(c, "code") : "NOPE-" + Users.UniqueSuffix())).ExpectErrorAsync(400, reason);
    }

    [Fact]
    public async Task CouponLimitsHoldUnderRaceAndRestoreOnCancel() // O-05, O-12, OR-03, BI-04, PRM-R07, PRM-R10, LLD 03 §5.4 COUPON_LIMIT_REACHED, VALIDATION_FAILED total_limit
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 10);
        var customers = new List<Customer>();
        for (var i = 0; i < 3; i++)
        {
            customers.Add(await Users.GoogleCustomerAsync());
            await SetLineAsync(customers[i], sku, 1);
        }

        // One use left, two checkouts at once: one gets it, the other is refused.
        var single = await CouponAsync(admin, totalLimit: 1);
        var code = Text(single, "code");
        var results = await Task.WhenAll(CheckoutRawAsync(customers[0], coupon: code), CheckoutRawAsync(customers[1], coupon: code));
        var won = Assert.Single(results, r => r.IsSuccessStatusCode);
        var winner = customers[Array.IndexOf(results, won)];
        var winning = await Client.JsonAsync(won);
        await Assert.Single(results, r => !r.IsSuccessStatusCode).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");

        // The winner pays and cancels: the use is restored (PRM-R10), so the third customer can have it.
        var paid = await PayAsync(winner, winning);
        await WaitForPackTaskAsync(Text(paid, "id")); // owner item: Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read (LLD 05 §6.1, F-02); waiting here keeps this test deterministic
        await winner.Http.PostJsonAsync($"/api/orders/{Text(paid, "id")}/cancel", new { version = (await GetOrderAsync(winner, Text(paid, "id"))).GetProperty("version") });
        await Poll.UntilAsync(
            async () => Items(await admin.Http.GetJsonAsync("/api/admin/coupons?pageSize=100"), "items").Where(c => Id(c) == Id(single)).ToArray(),
            found => found.Length == 1 && Cents(found[0], "usesCount") == 0,
            "the cancelled order's coupon use to be restored");
        await CheckoutAsync(customers[2], coupon: code);

        await SetLineAsync(customers[0], sku, 1); // a paid order takes its items out of the cart
        await SetLineAsync(customers[1], sku, 1);

        // A per-customer limit of 1: a second held use by the same customer is refused, another customer is not.
        var perCustomer = await CouponAsync(admin, perCustomerLimit: 1);
        await CheckoutAsync(customers[0], coupon: Text(perCustomer, "code"));
        await (await CheckoutRawAsync(customers[0], coupon: Text(perCustomer, "code"))).ExpectErrorAsync(400, "COUPON_LIMIT_REACHED");
        await CheckoutAsync(customers[1], coupon: Text(perCustomer, "code"));

        // UpdateCoupon: total_limit cannot go below the uses so far (two held).
        var update = new Dictionary<string, object>
        {
            ["version"] = perCustomer.GetProperty("version"),
            ["type"] = "percent",
            ["value"] = 10,
            ["scope"] = "order",
            ["scopeItems"] = Array.Empty<object>(),
            ["totalLimit"] = 1,
        };
        await (await admin.Http.SendAsync(HttpMethod.Put, $"/api/admin/coupons/{Id(perCustomer)}", update)).ExpectValidationAsync("total_limit");
    }

    [Fact]
    public async Task DeactivatedCouponStillCompletesAHeldCheckout() // PRM-R13, LLD 03 §8 "Coupon deactivated while held"
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 5);
        var holder = await Users.GoogleCustomerAsync();
        var late = await Users.GoogleCustomerAsync();
        var coupon = await CouponAsync(admin);
        var code = Text(coupon, "code");

        var checkout = await PendingOrderAsync(holder, sku, 1, code);
        Assert.True(Cents(checkout, "discountCents") > 0);
        var deactivated = await admin.Http.PostJsonAsync($"/api/admin/coupons/{Id(coupon)}/deactivate", new { version = coupon.GetProperty("version") });
        Assert.False(deactivated.TryGetProperty("active", out var active) && active.GetBoolean());

        await SetLineAsync(late, sku, 1);
        await (await CheckoutRawAsync(late, coupon: code)).ExpectErrorAsync(400, "COUPON_INACTIVE"); // new checkouts can no longer apply it
        var paid = await PayAsync(holder, checkout); // the held use still completes
        Assert.Equal(Cents(checkout, "discountCents"), Cents(paid, "discountCents"));
    }

    // ---- customer orders (ORD-R01, ORD-R04, ORD-R05, ORD-R06, ORD-R14, CHK-R12, CHK-R19) ----

    [Fact]
    public async Task CustomerListsAndReadsOnlyOwnOrders() // ORD-R01, LLD 03 §5.1 ListMyOrders, GetOrder, §5.4 NOT_FOUND, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var stranger = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 5);
        var older = await PendingOrderAsync(customer, sku, 1);
        var newer = await PendingOrderAsync(customer, sku, 2);

        var list = Items(await customer.Http.GetJsonAsync("/api/orders"), "items");
        Assert.Equal([Text(newer, "orderId"), Text(older, "orderId")], list.Select(o => Text(o, "id"))); // newest first
        Assert.Equal("pending_payment", Text(list[0], "status"));
        Assert.Equal("regular", Text(list[0], "kind"));
        Assert.Equal(Text(newer, "number"), Text(list[0], "number"));
        Assert.Equal(Cents(newer, "totalCents"), Cents(list[0], "totalCents"));
        Assert.False(string.IsNullOrEmpty(Text(list[0], "createdAt")));
        var firstPage = await customer.Http.GetJsonAsync("/api/orders?pageSize=1");
        Assert.Equal(Text(newer, "orderId"), Text(Assert.Single(Items(firstPage, "items")), "id"));
        var secondPage = await customer.Http.GetJsonAsync($"/api/orders?pageSize=1&pageToken={Uri.EscapeDataString(Text(firstPage, "nextPageToken"))}");
        Assert.Equal(Text(older, "orderId"), Text(Assert.Single(Items(secondPage, "items")), "id"));
        Assert.False(secondPage.TryGetProperty("nextPageToken", out _)); // the last page has no token
        Assert.Empty(Items(await stranger.Http.GetJsonAsync("/api/orders"), "items"));

        await (await stranger.Http.SendAsync(HttpMethod.Get, $"/api/orders/{Text(older, "orderId")}")).ExpectErrorAsync(404, "NOT_FOUND"); // another customer's order
        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/orders/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/orders/not-a-uuid")).ExpectValidationAsync("order_id");
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/orders?pageToken=!!!")).ExpectValidationAsync("page_token");
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/orders?pageSize=101")).ExpectValidationAsync("page_size");
    }

    [Fact]
    public async Task PaymentMakesTheOrderPaidAndRemovesOnlyTheBoughtItemsFromTheCart() // CHK-R12, CHK-R19, ORD-R02, ORD-R04, LLD 03 §6.4
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, bought) = await Shop.ProductAsync(admin);
        var (_, added) = await Shop.ProductAsync(admin);
        var checkout = await PendingOrderAsync(customer, bought, 1);
        await SetLineAsync(customer, added, 1); // added during the checkout: it stays

        var paid = await PayAsync(customer, checkout);
        Assert.Equal("paid", Text(paid, "status"));
        var last = Items(paid, "history")[^1];
        Assert.Equal(["pending_payment", "paid"], new[] { Text(last, "fromStatus"), Text(last, "toStatus") });
        Assert.Equal("system", Text(last, "actorType"));
        Assert.Equal(added.ToString(), Text(Assert.Single(Items(await customer.Http.GetJsonAsync("/api/cart"), "lines")), "skuId"));
    }

    [Fact]
    public async Task CustomerCancelsAPaidOrderAndTheStockComesBack() // O-12, ORD-R05, ORD-R06, LLD 03 §6.6, §5.4 CANCEL_NOT_ALLOWED, NOT_FOUND, CONCURRENCY_CONFLICT
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var other = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 2);
        var paid = await PaidOrderAsync(customer, sku, 1);
        var orderId = Text(paid, "id");
        var second = await PaidOrderAsync(customer, sku, 1); // stock is now 0
        await WaitForPackTaskAsync(orderId); // owner item: Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read (LLD 05 §6.1, F-02); waiting here keeps this test deterministic
        await SetLineAsync(other, sku, 1);
        Assert.True(Assert.Single(Items(await other.Http.GetJsonAsync("/api/cart"), "lines")).GetProperty("outOfStock").GetBoolean());

        // A stale version and another customer's order are refused, and nothing changes.
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/orders/{Text(second, "id")}/cancel", new { version = Cents(second, "version") + 5 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await other.Http.SendAsync(HttpMethod.Post, $"/api/orders/{orderId}/cancel", new { version = paid.GetProperty("version") })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/orders/{Guid.NewGuid()}/cancel", new { version = 1 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/orders/not-a-uuid/cancel", new { version = 1 })).ExpectValidationAsync("order_id");
        Assert.Equal("paid", Text(await GetOrderAsync(customer, orderId), "status"));

        var cancelled = await customer.Http.PostJsonAsync($"/api/orders/{orderId}/cancel", new { version = (await GetOrderAsync(customer, orderId)).GetProperty("version") });
        Assert.Equal("cancelled", Text(cancelled, "status"));
        Assert.Equal("customer", Text(cancelled, "cancelReason"));
        var last = Items(cancelled, "history")[^1];
        Assert.Equal(["paid", "cancelled"], new[] { Text(last, "fromStatus"), Text(last, "toStatus") });
        Assert.Equal("customer", Text(last, "actorType"));
        Assert.Equal(customer.Id.ToString(), Text(last, "actorId")); // a customer sees their own id
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/orders/{orderId}/cancel", new { version = cancelled.GetProperty("version") })).ExpectErrorAsync(400, "CANCEL_NOT_ALLOWED");

        // ORD-R06: the stock is released (an asynchronous command), so the other customer's cart no longer shows the line as out of stock.
        await Poll.UntilAsync(
            async () => Assert.Single(Items(await other.Http.GetJsonAsync("/api/cart"), "lines")),
            l => !(l.TryGetProperty("outOfStock", out var flag) && flag.GetBoolean()),
            "the cancelled order's stock to come back");
    }

    [Fact]
    public async Task CustomerCannotCancelAnOrderThatIsStillPendingPayment() // ORD-R05: only Paid or Awaiting stock, LLD 03 §5.4 CANCEL_NOT_ALLOWED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var checkout = await PendingOrderAsync(customer, sku);
        var order = await GetOrderAsync(customer, Text(checkout, "orderId"));

        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/orders/{Text(order, "id")}/cancel", new { version = order.GetProperty("version") })).ExpectErrorAsync(400, "CANCEL_NOT_ALLOWED");
        Assert.Equal("pending_payment", Text(await GetOrderAsync(customer, Text(order, "id")), "status"));
    }

    // ---- staff orders (ORD-R14, LLD 03 §5.1 SearchOrders, GetOrder, SupportCancelOrder) ----

    [Fact]
    public async Task StaffSearchAndReadAnyOrder() // LLD 03 §5.1 SearchOrders, GetOrder, §5.4 NOT_FOUND, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 5);
        var paid = await PaidOrderAsync(customer, sku, 1);
        var pending = await PendingOrderAsync(customer, sku, 1);
        var account = customer.Id.ToString();

        async Task<string[]> Search(string query) => Items(await admin.Http.GetJsonAsync("/api/admin/orders?" + query), "items").Select(o => Text(o, "id")).ToArray();

        Assert.Equal([Text(paid, "id")], await Search($"number={Uri.EscapeDataString(Text(paid, "number"))}"));
        Assert.Equal([Text(pending, "orderId"), Text(paid, "id")], await Search($"accountId={account}")); // newest first
        Assert.Equal([Text(paid, "id")], await Search($"accountId={account}&status=paid"));
        Assert.Equal([Text(pending, "orderId")], await Search($"accountId={account}&status=pending_payment"));
        Assert.Empty(await Search($"number={Uri.EscapeDataString(Text(paid, "number"))}&status=pending_payment"));
        Assert.Empty(await Search("number=NOPE-" + Users.UniqueSuffix()));
        Assert.Single(await Search($"accountId={account}&pageSize=1"));

        var read = await admin.Http.GetJsonAsync($"/api/admin/orders/{Text(paid, "id")}");
        Assert.Equal(account, Text(read, "accountId"));
        Assert.Equal(Text(paid, "number"), Text(read, "number"));
        await (await admin.Http.SendAsync(HttpMethod.Get, $"/api/admin/orders/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/orders/not-a-uuid")).ExpectValidationAsync("order_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/orders?status=bogus")).ExpectValidationAsync("status");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/orders?accountId=nope")).ExpectValidationAsync("account_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/orders?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/orders?pageToken=!!!")).ExpectValidationAsync("page_token");
    }

    [Fact]
    public async Task SupportCancelsAPaidOrderAndTheCustomerDoesNotSeeTheStaffDetails() // ORD-R14, LLD 03 §5.1 GetOrder (history), SupportCancelOrder, §5.4 CANCEL_NOT_ALLOWED, CONCURRENCY_CONFLICT, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var support = await Users.StaffAsync("support");
        var customer = await Users.GoogleCustomerAsync();
        var (_, sku) = await Shop.ProductAsync(admin, stock: 5);
        var paid = await PaidOrderAsync(customer, sku, 1);
        var pending = await PendingOrderAsync(customer, sku, 1);
        var path = $"/api/admin/orders/{Text(paid, "id")}/cancel";
        await WaitForPackTaskAsync(Text(paid, "id")); // owner item: Fulfillment CancelPackTask can answer PACKING_STARTED for a task created between its UPDATE and status read (LLD 05 §6.1, F-02); waiting here keeps this test deterministic
        var pendingVersion = (await GetOrderAsync(customer, Text(pending, "orderId"))).GetProperty("version");
        paid = await GetOrderAsync(customer, Text(paid, "id")); // the version as it is now

        // VALIDATION_FAILED reason, CANCEL_NOT_ALLOWED for a pending order, NOT_FOUND, a stale version.
        await (await support.Http.SendAsync(HttpMethod.Post, path, new { reason = "  ", version = paid.GetProperty("version") })).ExpectValidationAsync("reason");
        await (await support.Http.SendAsync(HttpMethod.Post, path, new { reason = new string('r', 501), version = paid.GetProperty("version") })).ExpectValidationAsync("reason");
        await (await support.Http.SendAsync(HttpMethod.Post, path, new { reason = "stale", version = Cents(paid, "version") + 5 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await support.Http.SendAsync(HttpMethod.Post, $"/api/admin/orders/{Text(pending, "orderId")}/cancel", new { reason = "too early", version = pendingVersion })).ExpectErrorAsync(400, "CANCEL_NOT_ALLOWED");
        await (await support.Http.SendAsync(HttpMethod.Post, $"/api/admin/orders/{Guid.NewGuid()}/cancel", new { reason = "unknown", version = 1 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await support.Http.SendAsync(HttpMethod.Post, "/api/admin/orders/not-a-uuid/cancel", new { reason = "bad id", version = 1 })).ExpectValidationAsync("order_id");

        var reason = "Customer called: wrong address " + Users.UniqueSuffix();
        var cancelled = await support.Http.PostJsonAsync(path, new { reason, version = paid.GetProperty("version") });
        Assert.Equal("cancelled", Text(cancelled, "status"));
        Assert.Equal("support", Text(cancelled, "cancelReason"));
        var staffRow = Items(cancelled, "history")[^1];
        Assert.Equal("staff", Text(staffRow, "actorType"));
        Assert.Equal(support.Id.ToString(), Text(staffRow, "actorId")); // staff see everything
        Assert.Equal(reason, Text(staffRow, "reason"));

        // The customer's own view keeps from, to, at and actor type, and drops the staff member's id and reason.
        var seen = Items(await GetOrderAsync(customer, Text(paid, "id")), "history")[^1];
        Assert.Equal(["paid", "cancelled", "staff"], new[] { Text(seen, "fromStatus"), Text(seen, "toStatus"), Text(seen, "actorType") });
        Assert.False(seen.TryGetProperty("actorId", out var id) && id.GetString() != "");
        Assert.False(seen.TryGetProperty("reason", out var why) && why.GetString() != "");
        Assert.False(string.IsNullOrEmpty(Text(seen, "at")));
    }

    // ---- coupons (PRM-R01 to PRM-R03, PRM-R12, PRM-R13, LLD 03 §5.1, §9) ----

    [Fact]
    public async Task CouponCreateListUpdateAndDeactivate() // PRM-R02, PRM-R12, PRM-R13, LLD 03 §5.1 CreateCoupon, ListCoupons, UpdateCoupon, DeactivateCoupon, §5.4 COUPON_CODE_TAKEN, CONCURRENCY_CONFLICT, NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var manager = await Users.StaffAsync("catalog_manager");
        var (product, _) = await Shop.ProductAsync(admin);
        var code = "E2e-" + Users.UniqueSuffix();

        var created = await CouponAsync(manager, code, value: 15, minSpendCents: 5_000, totalLimit: 100, perCustomerLimit: 3);
        Assert.Equal(code, Text(created, "code")); // as entered
        Assert.Equal("percent", Text(created, "type"));
        Assert.Equal(15, created.GetProperty("value").GetInt32());
        Assert.Equal("order", Text(created, "scope"));
        Assert.Equal(5_000, Cents(created, "minSpendCents"));
        Assert.Equal(100, created.GetProperty("totalLimit").GetInt32());
        Assert.Equal(3, created.GetProperty("perCustomerLimit").GetInt32());
        Assert.Equal(0, created.TryGetProperty("usesCount", out var uses) ? uses.GetInt32() : 0);
        Assert.True(created.GetProperty("active").GetBoolean());
        Assert.False(string.IsNullOrEmpty(Text(created, "createdAt")));
        var id = Id(created);
        await (await manager.Http.SendAsync(HttpMethod.Post, "/api/admin/coupons", new { code = code.ToUpperInvariant(), type = "fixed", value = 100, scope = "order" })).ExpectErrorAsync(409, "COUPON_CODE_TAKEN"); // PRM-R12: ignoring case

        var active = Items(await admin.Http.GetJsonAsync("/api/admin/coupons?active=true&pageSize=100"), "items");
        Assert.Contains(active, c => Id(c) == id);

        // UpdateCoupon replaces every field but the code, and the scope items.
        var starts = DateTime.UtcNow.AddDays(-1);
        var expires = DateTime.UtcNow.AddDays(30);
        var updated = await admin.Http.PutJsonAsync($"/api/admin/coupons/{id}", new
        {
            version = created.GetProperty("version"),
            type = "fixed",
            value = 700,
            scope = "selected",
            scopeItems = new[] { new { targetType = "product", targetId = product.ToString() } },
            startsAt = starts,
            expiresAt = expires,
            totalLimit = 50,
        });
        Assert.Equal(code, Text(updated, "code"));
        Assert.Equal("fixed", Text(updated, "type"));
        Assert.Equal(700, updated.GetProperty("value").GetInt32());
        Assert.Equal("selected", Text(updated, "scope"));
        var item = Assert.Single(Items(updated, "scopeItems"));
        Assert.Equal(["product", product.ToString()], new[] { Text(item, "targetType"), Text(item, "targetId") });
        Assert.False(updated.TryGetProperty("minSpendCents", out _)); // replaced: the old minimum is gone
        Assert.False(updated.TryGetProperty("perCustomerLimit", out _));
        Assert.Equal(50, updated.GetProperty("totalLimit").GetInt32());
        Assert.Equal(Cents(created, "version") + 1, Cents(updated, "version"));
        await (await admin.Http.SendAsync(HttpMethod.Put, $"/api/admin/coupons/{id}", new { version = created.GetProperty("version"), type = "percent", value = 5, scope = "order" })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");

        // PRM-R13: deactivate is versioned, repeating it keeps the coupon inactive, and an update does not reactivate it.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/coupons/{id}/deactivate", new { version = created.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var off = await admin.Http.PostJsonAsync($"/api/admin/coupons/{id}/deactivate", new { version = updated.GetProperty("version") });
        Assert.False(off.TryGetProperty("active", out var on) && on.GetBoolean());
        var again = await admin.Http.PostJsonAsync($"/api/admin/coupons/{id}/deactivate", new { version = off.GetProperty("version") });
        Assert.False(again.TryGetProperty("active", out on) && on.GetBoolean());
        var edited = await admin.Http.PutJsonAsync($"/api/admin/coupons/{id}", new { version = again.GetProperty("version"), type = "percent", value = 5, scope = "order" });
        Assert.False(edited.TryGetProperty("active", out on) && on.GetBoolean());
        Assert.Contains(Items(await admin.Http.GetJsonAsync("/api/admin/coupons?active=false&pageSize=100"), "items"), c => Id(c) == id);
        Assert.DoesNotContain(Items(await admin.Http.GetJsonAsync("/api/admin/coupons?active=true&pageSize=100"), "items"), c => Id(c) == id);

        // NOT_FOUND and VALIDATION_FAILED on the id.
        var unknown = Guid.NewGuid();
        await (await admin.Http.SendAsync(HttpMethod.Put, $"/api/admin/coupons/{unknown}", new { version = 1, type = "percent", value = 5, scope = "order" })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/coupons/{unknown}/deactivate", new { version = 1 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Put, "/api/admin/coupons/not-a-uuid", new { version = 1, type = "percent", value = 5, scope = "order" })).ExpectValidationAsync("coupon_id");
        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/coupons/not-a-uuid/deactivate", new { version = 1 })).ExpectValidationAsync("coupon_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/coupons?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/coupons?pageToken=!!!")).ExpectValidationAsync("page_token");
    }

    [Theory]
    [InlineData("code-short", "code")]
    [InlineData("code-space", "code")]
    [InlineData("type", "type")]
    [InlineData("percent-zero", "value")]
    [InlineData("percent-over", "value")]
    [InlineData("fixed-zero", "value")]
    [InlineData("scope", "scope")]
    [InlineData("selected-empty", "scope_items")]
    [InlineData("order-with-items", "scope_items")]
    [InlineData("target-type", "target_type")]
    [InlineData("target-id", "target_id")]
    [InlineData("min-spend", "min_spend_cents")]
    [InlineData("expires-before-starts", "expires_at")]
    [InlineData("total-limit", "total_limit")]
    [InlineData("per-customer-limit", "per_customer_limit")]
    public async Task CouponCreateRejectsBadInput(string what, string field) // PRM-R02, LLD 03 §9, §5.4 VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var item = new { targetType = "product", targetId = Guid.NewGuid().ToString() };
        var body = new Dictionary<string, object> { ["code"] = "E2E-" + Users.UniqueSuffix(), ["type"] = "percent", ["value"] = 10, ["scope"] = "order" };
        switch (what)
        {
            case "code-short": body["code"] = "ab"; break;
            case "code-space": body["code"] = "bad code"; break;
            case "type": body["type"] = "bogus"; break;
            case "percent-zero": body["value"] = 0; break;
            case "percent-over": body["value"] = 101; break;
            case "fixed-zero": body["type"] = "fixed"; body["value"] = 0; break;
            case "scope": body["scope"] = "bogus"; break;
            case "selected-empty": body["scope"] = "selected"; break;
            case "order-with-items": body["scopeItems"] = new[] { item }; break;
            case "target-type": body["scope"] = "selected"; body["scopeItems"] = new[] { new { targetType = "brand", item.targetId } }; break;
            case "target-id": body["scope"] = "selected"; body["scopeItems"] = new[] { new { item.targetType, targetId = "not-a-uuid" } }; break;
            case "min-spend": body["minSpendCents"] = 0; break;
            case "expires-before-starts": body["startsAt"] = DateTime.UtcNow.AddDays(2); body["expiresAt"] = DateTime.UtcNow.AddDays(1); break;
            case "total-limit": body["totalLimit"] = 0; break;
            case "per-customer-limit": body["perCustomerLimit"] = 0; break;
            default: throw new ArgumentOutOfRangeException(nameof(what));
        }

        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/coupons", body)).ExpectValidationAsync(field);
    }

    // ---- helpers ----

    /// <summary>The <c>reason</c> of a bloom error response.</summary>
    private static async Task<string> ReasonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            return doc.RootElement.GetProperty("details")[0].GetProperty("reason").GetString()!;
        }
    }

    private static string Fill(string path) => path.Replace("{id}", Guid.NewGuid().ToString());

    private static object? BodyFor(string method) => method is "POST" or "PUT" ? new { } : null;

    /// <summary>LLD 03 §6.3 step 6: <c>round_half_up(net × rate / 10000)</c>.</summary>
    private static long Tax(long net, long rateBp) => (net * rateBp + 5_000) / 10_000;
}
