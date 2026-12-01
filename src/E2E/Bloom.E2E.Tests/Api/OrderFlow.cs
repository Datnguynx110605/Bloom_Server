using System.Text.Json;

namespace Bloom.E2E.Tests;

/// <summary>Cart, checkout, payment and coupon steps shared by the order and payment API tests (request shapes of LLD 03 §5.1).</summary>
internal static class OrderFlow
{
    /// <summary>An int64 field: proto3 JSON writes it as a string, and leaves out a zero.</summary>
    public static long Cents(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? 0 : v.ValueKind == JsonValueKind.String ? long.Parse(v.GetString()!) : v.GetInt64();

    /// <summary>An array property, empty when the transcoder left it out.</summary>
    public static JsonElement[] Items(JsonElement e, string name = "items") => e.TryGetProperty(name, out var a) ? a.EnumerateArray().ToArray() : [];

    public static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

    public static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    /// <summary>A valid US address (CHK-R06); a test overrides the field it wants to break.</summary>
    public static object Address(string? name = null, string[]? lines = null, string? city = null, string? state = null, string? zip = null, string? phone = null) => new
    {
        name = name ?? "E2E Buyer",
        lines = lines ?? ["1 Market St"],
        city = city ?? "San Francisco",
        state = state ?? "CA",
        zip = zip ?? "94105",
        phone = phone ?? "+14155550100",
    };

    /// <summary>Sets the line (absolute quantity) at the caller's current cart version, and returns the raw answer for a test that expects a refusal.</summary>
    public static async Task<HttpResponseMessage> TrySetLineAsync(Customer customer, Guid skuId, int quantity = 1, string kind = "product", int? parentLineNo = null)
    {
        var cart = await customer.Http.GetJsonAsync("/api/cart");
        var body = new Dictionary<string, object> { ["kind"] = kind, ["skuId"] = skuId, ["quantity"] = quantity, ["version"] = Cents(cart, "version") };
        if (parentLineNo is { } parent) body["parentLineNo"] = parent;
        return await customer.Http.SendAsync(HttpMethod.Put, "/api/cart/lines", body);
    }

    /// <summary>The cart with <paramref name="quantity"/> of the SKU (absolute).</summary>
    public static async Task<JsonElement> SetLineAsync(Customer customer, Guid skuId, int quantity = 1, string kind = "product", int? parentLineNo = null) =>
        await Client.JsonAsync(await TrySetLineAsync(customer, skuId, quantity, kind, parentLineNo));

    public static Task<HttpResponseMessage> CheckoutRawAsync(Customer customer, Guid? key = null, string shipping = "standard", string? coupon = null, object? shipTo = null)
    {
        var body = new Dictionary<string, object> { ["cart"] = new { }, ["shipTo"] = shipTo ?? Address(), ["shippingOption"] = shipping };
        if (coupon is not null) body["couponCode"] = coupon;
        return customer.Http.SendAsync(HttpMethod.Post, "/api/checkout", body, key ?? Guid.NewGuid());
    }

    /// <summary>The 200 answer of <c>POST /api/checkout</c> for the cart as it is.</summary>
    public static async Task<JsonElement> CheckoutAsync(Customer customer, Guid? key = null, string shipping = "standard", string? coupon = null) =>
        await Client.JsonAsync(await CheckoutRawAsync(customer, key, shipping, coupon));

    /// <summary>A checkout of <paramref name="quantity"/> of the SKU alone in the cart.</summary>
    public static async Task<JsonElement> PendingOrderAsync(Customer customer, Guid skuId, int quantity = 1, string? coupon = null)
    {
        await SetLineAsync(customer, skuId, quantity);
        return await CheckoutAsync(customer, coupon: coupon);
    }

    public static Task<JsonElement> GetOrderAsync(Customer customer, string orderId) => customer.Http.GetJsonAsync($"/api/orders/{orderId}");

    /// <summary>Pays the checkout's Stripe session through the fake and waits for the webhook to make the order <c>paid</c> (CHK-R12).</summary>
    public static async Task<JsonElement> PayAsync(Customer customer, JsonElement checkout)
    {
        await Fakes.PayAsync(SessionId(checkout));
        return await WaitForStatusAsync(customer, checkout.GetProperty("orderId").GetString()!, "paid");
    }

    /// <summary>
    /// Waits until fulfillment lists the order's pack task with <paramref name="status"/> (it arrives by message after <c>paid</c>), through <c>GET /api/admin/fulfillment/tasks</c>, and returns it.
    /// The list is oldest first and shared with every test that pays, so the pending tasks are paged through, at most 10 pages of 100 per probe.
    /// </summary>
    public static async Task<JsonElement> PackTaskAsync(string orderId, string status = "pending")
    {
        var admin = await Users.AdminAsync();
        var found = await Poll.UntilAsync(
            async Task<JsonElement?> () =>
            {
                var token = "";
                for (var page = 1; page <= 10; page++)
                {
                    var body = await admin.Http.GetJsonAsync($"/api/admin/fulfillment/tasks?status={status}&pageSize=100&pageToken={Uri.EscapeDataString(token)}");
                    var task = Items(body).Where(t => Text(t, "orderId") == orderId).Cast<JsonElement?>().FirstOrDefault();
                    if (task is not null) return task;
                    token = body.TryGetProperty("nextPageToken", out var next) ? next.GetString()! : ""; // the last page's token is empty
                    if (token == "") break;
                }
                return null;
            },
            task => task is not null,
            $"fulfillment to list a {status} pack task of order {orderId}");
        return found!.Value;
    }

    /// <summary>Only the tests that cancel call it (owner item: LLD 05 §6.1, F-02).</summary>
    public static async Task WaitForPackTaskAsync(string orderId) => await PackTaskAsync(orderId);

    public static async Task<JsonElement> PaidOrderAsync(Customer customer, Guid skuId, int quantity = 1, string? coupon = null) =>
        await PayAsync(customer, await PendingOrderAsync(customer, skuId, quantity, coupon));

    public static Task<JsonElement> WaitForStatusAsync(Customer customer, string orderId, string status) =>
        Poll.UntilAsync(() => GetOrderAsync(customer, orderId), o => Text(o, "status") == status, $"order {orderId} to be {status}");

    public static string SessionId(JsonElement checkout) => Fakes.SessionIdFromCheckoutUrl(checkout.GetProperty("paymentUrl").GetString()!);

    /// <summary>An active coupon (LLD 03 §5.1 CreateCoupon). The code defaults to a unique one.</summary>
    public static async Task<JsonElement> CouponAsync(
        Staff admin, string? code = null, string type = "percent", int value = 10, string scope = "order", IEnumerable<(string TargetType, string TargetId)>? items = null,
        long? minSpendCents = null, DateTime? startsAt = null, DateTime? expiresAt = null, int? totalLimit = null, int? perCustomerLimit = null)
    {
        var body = new Dictionary<string, object>
        {
            ["code"] = code ?? "E2E-" + Users.UniqueSuffix().ToUpperInvariant(),
            ["type"] = type,
            ["value"] = value,
            ["scope"] = scope,
            ["scopeItems"] = (items ?? []).Select(i => new { i.TargetType, i.TargetId }).ToArray(),
        };
        if (minSpendCents is { } min) body["minSpendCents"] = min;
        if (startsAt is { } starts) body["startsAt"] = starts;
        if (expiresAt is { } expires) body["expiresAt"] = expires;
        if (totalLimit is { } total) body["totalLimit"] = total;
        if (perCustomerLimit is { } per) body["perCustomerLimit"] = per;
        return await admin.Http.PostJsonAsync("/api/admin/coupons", body);
    }

    /// <summary>A published warranty plan of 12 months, eligible for the device product (CAT-R07), and its SKU.</summary>
    public static async Task<Guid> PlanSkuAsync(Staff admin, Guid deviceProductId, long priceCents = 12900)
    {
        var suffix = Users.UniqueSuffix();
        var category = await admin.Http.PostJsonAsync("/api/admin/catalog/categories", new { name = "e2e-plan-" + suffix, slug = "e2e-plan-" + suffix });
        var plan = await admin.Http.PostJsonAsync(
            "/api/admin/catalog/products",
            new { categoryId = Id(category), kind = "warranty_plan", name = "e2e-plan-" + suffix, slug = "e2e-plan-" + suffix, descriptionMd = "E2E plan.", coverageMonths = 12 });
        var sku = await admin.Http.PostJsonAsync($"/api/admin/catalog/products/{Id(plan)}/skus", new { code = "E2E-PLAN-" + suffix.ToUpperInvariant(), priceCents });
        var draft = await admin.Http.GetJsonAsync($"/api/admin/catalog/products/{Id(plan)}");
        var published = await admin.Http.PostJsonAsync($"/api/admin/catalog/products/{Id(plan)}/publish", new { version = draft.GetProperty("version") });
        await admin.Http.PutJsonAsync($"/api/admin/catalog/products/{Id(plan)}/eligibility", new { eligibleProductIds = new[] { deviceProductId.ToString() }, version = published.GetProperty("version") });
        return Guid.Parse(Id(sku));
    }
}
