using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Flows;

/// <summary>A customer with the pass the waiting room gave them.</summary>
internal sealed record Admission(Customer Customer, string Pass, DateTimeOffset ExpiresAt);

/// <summary>The counters of one launch SKU as the catalog manager sees them (LLD 01 §4.1 <c>launch_skus</c>).</summary>
internal sealed record Counts(int Allocation, int Held, int Sold);

/// <summary>Steps a customer and the staff take at a launch (HLD §8.1, §8.5), through the gateway, for the launch and pre-order flow tests.</summary>
internal static class LaunchFlow
{
    public const string Admin = "/api/admin/launches";

    /// <summary>A published launch (limit per account, units on hand <paramref name="stock"/>, 0 for none) that opens in 12 s, admitting up to 10 customers a second.</summary>
    public static Task<(Guid LaunchId, Guid ProductId, Guid SkuId)> LaunchAsync(Staff admin, int allocation, int limit, int stock) =>
        Shop.LaunchAsync(admin, allocation, limit, stock, TimeSpan.FromSeconds(12), admissionRate: 10);

    /// <summary>
    /// A customer who waits out a 429, because the waiting-room status and the checkout have a per-user bucket (LLD 07 §4.2) and a flow polls and retries. Same account, own address.
    /// </summary>
    public static Customer Patient(Customer customer) => customer with { Http = new Client(Users.CustomerIp(), customer.Http.Token) { WaitOutRateLimit = true } };

    public static async Task<Customer> BuyerAsync() => Patient(await Users.GoogleCustomerAsync());

    public static string Room(Guid launchId) => $"/api/launches/{launchId}/waiting-room";

    public static Task<JsonElement> JoinAsync(Customer customer, Guid launchId) => customer.Http.PostJsonAsync(Room(launchId));

    public static Task<JsonElement> StatusAsync(Customer customer, Guid launchId) => customer.Http.GetJsonAsync(Room(launchId));

    /// <summary>Polls the status until the customer has a pass (admission starts at launch time and runs every second, LLD 01 §6.4).</summary>
    public static async Task<Admission> AdmittedAsync(Customer customer, Guid launchId)
    {
        var status = await Poll.UntilAsync(() => StatusAsync(customer, launchId), s => Text(s, "state") == "admitted", $"{customer.Email} to be admitted", TimeSpan.FromSeconds(90));
        return new Admission(customer, Text(status, "passToken"), DateTimeOffset.Parse(Text(status, "passExpiresAt")));
    }

    /// <summary>
    /// The catalog learns the launch stage from a message and order prices a launch SKU by it (LLD 08 §6.1), so a checkout waits until the storefront shows the launch as open for pre-orders.
    /// </summary>
    public static async Task StorefrontOpenAsync(Guid productId)
    {
        var shopper = Users.Anonymous();
        await Poll.UntilAsync(
            () => shopper.GetJsonAsync($"/api/catalog/products/{productId}"),
            p => p.TryGetProperty("launch", out var launch) && Text(launch, "stage") == "preorder_open",
            $"the storefront to show product {productId} open for pre-orders",
            TimeSpan.FromSeconds(60));
    }

    /// <summary>The raw answer of <c>POST /api/checkout</c> for a launch order of one product line (LLD 03 §5.1 <c>launch</c> source).</summary>
    public static Task<HttpResponseMessage> CheckoutRawAsync(Customer customer, Guid launchId, string pass, Guid skuId, int quantity = 1, Guid? key = null, object? shipTo = null) =>
        CheckoutLinesRawAsync(customer, launchId, pass, [(skuId, quantity)], key, shipTo);

    public static Task<HttpResponseMessage> CheckoutLinesRawAsync(Customer customer, Guid launchId, string pass, (Guid SkuId, int Quantity)[] lines, Guid? key = null, object? shipTo = null) =>
        customer.Http.SendAsync(
            HttpMethod.Post,
            "/api/checkout",
            new
            {
                launch = new { launchId, passToken = pass, lines = lines.Select(l => new { kind = "product", skuId = l.SkuId, quantity = l.Quantity }).ToArray() },
                shipTo = shipTo ?? Address(),
                shippingOption = "standard",
            },
            key ?? Guid.NewGuid());

    /// <summary>Two of three customers who joined a launch with two units are admitted (LCH-R08, L-08: passes never pass the units left), the third stays queued.</summary>
    public static async Task<(Admission First, Admission Second, Customer Queued)> TwoOfThreeAsync(Guid launchId, Customer a, Customer b, Customer c)
    {
        Customer[] buyers = [a, b, c];
        var statuses = await Poll.UntilAsync(
            async () => await Task.WhenAll(buyers.Select(buyer => StatusAsync(buyer, launchId))),
            all => all.Count(s => Text(s, "state") == "admitted") >= 2,
            "two of the three customers to be admitted",
            TimeSpan.FromSeconds(90));
        var seen = buyers.Zip(statuses).ToArray();
        var admitted = seen.Where(p => Text(p.Second, "state") == "admitted").Select(p => new Admission(p.First, Text(p.Second, "passToken"), DateTimeOffset.Parse(Text(p.Second, "passExpiresAt")))).ToArray();
        Assert.Equal(2, admitted.Length);
        var queued = seen.Single(p => Text(p.Second, "state") != "admitted");
        Assert.Equal("queued", Text(queued.Second, "state"));
        return (admitted[0], admitted[1], queued.First);
    }

    /// <summary>The 200 answer of a launch checkout.</summary>
    public static async Task<JsonElement> CheckoutAsync(Admission buyer, Guid launchId, Guid skuId, int quantity = 1) =>
        await Client.JsonAsync(await CheckoutRawAsync(buyer.Customer, launchId, buyer.Pass, skuId, quantity));

    /// <summary>Pays the launch checkout through the Stripe fake and waits for <c>awaiting_stock</c> (LLD 03 §6.4: a paid launch order waits for stock and the release).</summary>
    public static async Task<JsonElement> PayPreorderAsync(Customer customer, JsonElement checkout)
    {
        await Fakes.PayAsync(SessionId(checkout));
        return await WaitForStatusAsync(customer, Text(checkout, "orderId"), "awaiting_stock");
    }

    /// <summary>The counters of the SKU. Every read checks BI-01: held plus sold never pass the allocation.</summary>
    public static async Task<Counts> CountsAsync(Staff admin, Guid launchId, Guid skuId)
    {
        var sku = Items(await admin.Http.GetJsonAsync($"{Admin}/{launchId}"), "skus").Single(s => Text(s, "skuId") == skuId.ToString());
        var counts = new Counts((int)Cents(sku, "allocation"), (int)Cents(sku, "held"), (int)Cents(sku, "sold"));
        Assert.True(counts.Held + counts.Sold <= counts.Allocation, $"BI-01 broken: {counts}");
        return counts;
    }

    public static Task<Counts> WaitForCountsAsync(Staff admin, Guid launchId, Guid skuId, int held, int sold) =>
        Poll.UntilAsync(() => CountsAsync(admin, launchId, skuId), c => c.Held == held && c.Sold == sold, $"launch SKU {skuId} to have held {held} and sold {sold}");

    /// <summary>The stock row of a SKU a warehouse member sees (none before the first receipt, so the caller polls).</summary>
    public static async Task<JsonElement?> StockAsync(Staff staff, Guid skuId) =>
        Items(await staff.Http.GetJsonAsync($"/api/admin/inventory/stock?skuIds={skuId}")).Cast<JsonElement?>().SingleOrDefault();

    /// <summary>Receives <paramref name="quantity"/> units of the SKU as the warehouse would (INV-R08).</summary>
    public static async Task ReceiveAsync(Staff warehouse, Guid skuId, int quantity) =>
        await Client.JsonAsync(await warehouse.Http.SendAsync(HttpMethod.Post, "/api/admin/inventory/receipts", new { note = "e2e", lines = new[] { new { skuId, quantity } } }, Guid.NewGuid()));

    /// <summary>The release date moved to just ahead, so the scheduler (every 5 s, LLD 01 §6.1) releases the launch (LCH-R27): the date must be in the future.</summary>
    public static async Task ReleaseSoonAsync(Staff admin, Guid launchId)
    {
        var version = Cents(await admin.Http.GetJsonAsync($"{Admin}/{launchId}"), "version");
        await admin.Http.PutJsonAsync($"{Admin}/{launchId}/release-date", new { releaseDate = DateTime.UtcNow.AddSeconds(6), version });
        await Poll.UntilAsync(
            () => admin.Http.GetJsonAsync($"{Admin}/{launchId}"), l => Text(l, "stage") == "released", $"launch {launchId} to be released", TimeSpan.FromSeconds(60));
    }

    /// <summary>The same token with one character of its payload changed, so the signature no longer fits (L-16).</summary>
    public static string Tampered(string pass) => pass[..10] + (pass[10] == 'A' ? 'B' : 'A') + pass[11..];
}
