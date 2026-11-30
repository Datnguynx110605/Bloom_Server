using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>An order whose parcel the warehouse handed over: the pack task as it was packed, the outbound shipment and the serials scanned in order.</summary>
internal sealed record Parcel(Customer Customer, string OrderId, Guid SkuId, string TaskId, string ShipmentId, string Tracking, string[] Serials);

/// <summary>Packing, label and handover steps of LLD 05 §6.1 to §6.3 for the fulfillment API tests, driven through the gateway as the warehouse would.</summary>
internal static class FulfillmentFlow
{
    public const string Route = "/api/admin/fulfillment";

    public static string NewSerial() => "E2E" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();

    /// <summary>A published, serialized physical product (CAT-R14) with one SKU and <paramref name="units"/> units received with one serial each (INV-R07).</summary>
    public static async Task<(Guid ProductId, Guid SkuId, string[] Serials)> SerializedProductAsync(Staff admin, int units, long priceCents = 19900)
    {
        var suffix = Users.UniqueSuffix();
        var category = await admin.Http.PostJsonAsync("/api/admin/catalog/categories", new { name = "e2e-ful-" + suffix, slug = "e2e-ful-" + suffix });
        var product = await admin.Http.PostJsonAsync(
            "/api/admin/catalog/products",
            new { categoryId = Id(category), kind = "physical", name = "e2e-" + suffix, slug = "e2e-" + suffix, descriptionMd = "E2E serialized product.", serialized = true });
        var sku = await admin.Http.PostJsonAsync($"/api/admin/catalog/products/{Id(product)}/skus", new { code = "E2E-" + suffix.ToUpperInvariant(), priceCents });
        var serials = Enumerable.Range(0, units).Select(_ => NewSerial()).ToArray();
        await admin.Http.PostJsonAsync(
            "/api/admin/inventory/receipts",
            new { note = "e2e", lines = new[] { new { skuId = Id(sku), quantity = units, serials, imeis = Array.Empty<string>() } } },
            Guid.NewGuid());
        var draft = await admin.Http.GetJsonAsync($"/api/admin/catalog/products/{Id(product)}");
        await admin.Http.PostJsonAsync($"/api/admin/catalog/products/{Id(product)}/publish", new { version = draft.GetProperty("version") });
        return (Guid.Parse(Id(product)), Guid.Parse(Id(sku)), serials);
    }

    /// <summary>A paid order of <paramref name="quantity"/> of the SKU (line 1) and, when given, one warranty plan for it (line 2). Returns the order id and its pending pack task.</summary>
    public static async Task<(string OrderId, JsonElement Task)> PaidAsync(Customer customer, Guid skuId, int quantity, Guid? planSku = null, string shipping = "standard", string? coupon = null)
    {
        await SetLineAsync(customer, skuId, quantity);
        if (planSku is { } plan) await SetLineAsync(customer, plan, 1, "warranty_plan", parentLineNo: 1);
        var paid = await PayAsync(customer, await CheckoutAsync(customer, shipping: shipping, coupon: coupon));
        var orderId = Id(paid);
        return (orderId, await PackTaskAsync(orderId));
    }

    /// <summary>Starts the task, scans <paramref name="serials"/> on line 1 in order and completes packing (LLD 05 §6.2). Returns the packed task and its shipment.</summary>
    public static async Task<(JsonElement Task, JsonElement Shipment)> PackAsync(Staff warehouse, JsonElement task, string[] serials)
    {
        var id = Id(task);
        var started = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{id}/start", new { version = task.GetProperty("version") });
        foreach (var serial in serials) await warehouse.Http.PostJsonAsync($"{Route}/tasks/{id}/serials", new { lineNo = 1, serial });
        var done = await warehouse.Http.PostJsonAsync($"{Route}/tasks/{id}/complete", new { version = started.GetProperty("version") }); // scans do not change the version, only the status moves it
        return (done.GetProperty("task"), done.GetProperty("shipment"));
    }

    /// <summary>The label worker buys the label on its own (§6.6, every 5 s); the scan is repeated until the label is ready, then the shipment is handed over by its tracking number (§6.2 step 4).</summary>
    public static async Task<JsonElement> HandOverAsync(Staff warehouse, string shipmentId)
    {
        var label = await Poll.UntilAsync(() => Fakes.LabelAsync(Guid.Parse(shipmentId)), l => l is not null, $"fulfillment to buy the label of shipment {shipmentId}");
        var (_, body) = await Poll.UntilAsync(
            async () =>
            {
                using var response = await warehouse.Http.SendAsync(HttpMethod.Post, $"{Route}/handover", new { trackingNumber = label!.TrackingNumber });
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            },
            r => r.Item1 == 200,
            $"fulfillment to mark the label of shipment {shipmentId} ready for handover");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>A product of <paramref name="serials"/> units, one order of <paramref name="quantity"/> units, packed and handed over. Spare units stay in stock for a reship.</summary>
    public static async Task<Parcel> ShippedAsync(int quantity = 1, int spare = 0, bool withPlan = false, string shipping = "standard", string? coupon = null)
    {
        var admin = await Users.AdminAsync();
        var warehouse = await Users.StaffAsync("warehouse");
        var customer = await Users.GoogleCustomerAsync();
        var (productId, skuId, stock) = await SerializedProductAsync(admin, quantity + spare);
        var plan = withPlan ? await PlanSkuAsync(admin, productId) : (Guid?)null;
        var (orderId, task) = await PaidAsync(customer, skuId, quantity, plan, shipping, coupon);
        var serials = stock[..quantity];
        var (packed, shipment) = await PackAsync(warehouse, task, serials);
        var handed = await HandOverAsync(warehouse, Id(shipment));
        return new Parcel(customer, orderId, skuId, Id(packed), Id(shipment), Text(handed, "trackingNumber"), serials);
    }

    /// <summary>A shipped parcel the carrier reports delivered: the order is <c>delivered</c> for the customer and the coverages are active (§6.3).</summary>
    public static async Task<Parcel> DeliveredAsync(int quantity = 1, bool withPlan = false, string shipping = "standard", string? coupon = null)
    {
        var parcel = await ShippedAsync(quantity, withPlan: withPlan, shipping: shipping, coupon: coupon);
        await Fakes.TrackAsync(parcel.Tracking, "DELIVERED");
        await WaitForStatusAsync(parcel.Customer, parcel.OrderId, "delivered");
        return parcel;
    }
}
