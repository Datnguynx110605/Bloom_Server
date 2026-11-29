using System.Net;
using System.Text.Json;

namespace Bloom.E2E.Tests;

/// <summary>Builders for the catalog, stock and launches a test needs (request shapes of deploy/loadtest/k6/lib/admin.js). Every call makes new, uniquely named data.</summary>
public static class Shop
{
    private static readonly SemaphoreSlim CategoryGate = new(1, 1);
    private static Guid? _categoryId;

    /// <summary>A physical product with one SKU priced <paramref name="priceCents"/>, <paramref name="stock"/> units received, and published when asked.</summary>
    public static async Task<(Guid ProductId, Guid SkuId)> ProductAsync(Staff admin, long priceCents = 19900, int stock = 10, bool publish = true)
    {
        var (productId, skuId, version) = await CreateAsync(admin, priceCents);
        if (stock > 0) await ReceiveAsync(admin, skuId, stock);
        if (publish) await SendAsync(admin, HttpMethod.Post, $"/api/admin/catalog/products/{productId}/publish", new { version });
        return (productId, skuId);
    }

    /// <summary>A published launch of one new product and SKU that opens in <paramref name="opensIn"/> (01-launch §4.1: the release date is after the launch time).</summary>
    public static async Task<(Guid LaunchId, Guid ProductId, Guid SkuId)> LaunchAsync(
        Staff admin, int allocation, int purchaseLimit, int stock, TimeSpan opensIn, int admissionRate)
    {
        var (productId, skuId, _) = await CreateAsync(admin, 19900); // not published: the launch's stage drives its visibility
        await ReceiveAsync(admin, skuId, stock);
        var launchTime = DateTime.UtcNow + opensIn; // counted after the product and stock exist; UTC, so it is written with a Z
        var launch = await SendAsync(admin, HttpMethod.Post, "/api/admin/launches", new { name = "e2e-launch-" + Users.UniqueSuffix(), launchTime, releaseDate = launchTime.AddDays(1), admissionRate });
        var id = launch.GetProperty("id").GetGuid();
        launch = await SendAsync(admin, HttpMethod.Post, $"/api/admin/launches/{id}/products", new { productId, purchaseLimit });
        launch = await SendAsync(admin, HttpMethod.Post, $"/api/admin/launches/{id}/skus", new { skuId, productId, allocation });
        await SendAsync(admin, HttpMethod.Post, $"/api/admin/launches/{id}/publish", new { version = launch.GetProperty("version") });
        return (id, productId, skuId);
    }

    private static async Task<(Guid ProductId, Guid SkuId, JsonElement Version)> CreateAsync(Staff admin, long priceCents)
    {
        var name = "e2e-" + Users.UniqueSuffix();
        var product = await SendAsync(admin, HttpMethod.Post, "/api/admin/catalog/products",
            new { categoryId = await CategoryAsync(admin), kind = "physical", name, slug = name, descriptionMd = "E2E product." });
        var productId = product.GetProperty("id").GetGuid();
        await SendAsync(admin, HttpMethod.Post, $"/api/admin/catalog/products/{productId}/skus", new { code = name.ToUpperInvariant(), priceCents });
        product = await SendAsync(admin, HttpMethod.Get, $"/api/admin/catalog/products/{productId}");
        return (productId, product.GetProperty("skus")[0].GetProperty("id").GetGuid(), product.GetProperty("version"));
    }

    private static Task ReceiveAsync(Staff admin, Guid skuId, int quantity) =>
        SendAsync(admin, HttpMethod.Post, "/api/admin/inventory/receipts", new { note = "e2e", lines = new[] { new { skuId, quantity } } }, Guid.NewGuid());

    /// <summary>The category <c>e2e-shop</c>, created on first use (the slug is unique, so a second run on the same stack finds it).</summary>
    private static async Task<Guid> CategoryAsync(Staff admin)
    {
        await CategoryGate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (_categoryId is { } known) return known;
            var list = await SendAsync(admin, HttpMethod.Get, "/api/catalog/categories");
            var found = list.TryGetProperty("categories", out var all) ? all.EnumerateArray().Where(c => c.GetProperty("slug").GetString() == "e2e-shop").ToList() : [];
            var created = found.Count > 0 ? found[0] : await SendAsync(admin, HttpMethod.Post, "/api/admin/catalog/categories", new { name = "e2e-shop", slug = "e2e-shop" });
            return (_categoryId = created.GetProperty("id").GetGuid()).Value;
        }
        finally
        {
            CategoryGate.Release();
        }
    }

    /// <summary>The admin's calls share one rate-limit bucket (120/min, burst 60), so a 429 is waited out for its <c>Retry-After</c>, as the k6 scripts do.</summary>
    private static async Task<JsonElement> SendAsync(Staff admin, HttpMethod method, string path, object? body = null, Guid? idempotencyKey = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await admin.Http.SendAsync(method, path, body, idempotencyKey);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 60) return await Client.JsonAsync(response);
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
            response.Dispose();
            await Task.Delay(wait, TestContext.Current.CancellationToken);
        }
    }
}
