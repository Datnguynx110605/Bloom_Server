using System.Text.Json;
using Bloom.Catalog.Caching;
using Bloom.Catalog.Consumers;
using Bloom.Catalog.Contracts;
using Bloom.Catalog.Data;
using Bloom.Catalog.Domain;
using Bloom.Catalog.Worker;
using Bloom.Identity.Contracts;
using Bloom.Launch.Contracts;
using Bloom.Shared.Caching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

namespace Bloom.Catalog.Tests;

/// <summary>Cache-aside of <c>ListReviews</c>, <c>AdminListProducts</c>, <c>AdminGetProduct</c> and <c>AdminListReviews</c>, and the writers that drop them.</summary>
public class ReadCacheTests(Containers containers)
{
    private const string Admin = "/api/admin/catalog";
    private static readonly TestCaller Manager = TestCaller.Staff("catalog_manager");
    private static readonly TestCaller Support = TestCaller.Staff("support");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> GetAdminProductAsync(TestCatalog t, Guid id) => t.SendAsync(HttpMethod.Get, $"{Admin}/products/{id}", caller: Manager);

    private static Task<HttpResponseMessage> ListAdminProductsAsync(TestCatalog t) => t.SendAsync(HttpMethod.Get, $"{Admin}/products", caller: Manager);

    private static Task<HttpResponseMessage> ListAdminReviewsAsync(TestCatalog t) => t.SendAsync(HttpMethod.Get, $"{Admin}/reviews", caller: Support);

    private static Task<HttpResponseMessage> ListReviewsAsync(TestCatalog t, Guid product, TestCaller? caller = null) =>
        t.SendAsync(HttpMethod.Get, $"/api/catalog/products/{product}/reviews", caller: caller);

    private static Task<HttpResponseMessage> WriteReviewAsync(TestCatalog t, Guid product, Guid account, object body) =>
        t.SendAsync(HttpMethod.Put, $"/api/reviews/{product}", body, TestCaller.Customer(account));

    /// <summary>Deletes are fire-and-forget, so the key may take a moment to go.</summary>
    private static Task GoneAsync(TestCatalog t, string key) =>
        Poll.UntilAsync(async () => !await t.Redis.KeyExistsAsync(key), 5, $"{key} deleted");

    private static async Task<(Product Product, Guid Account)> ReviewedProductAsync(TestCatalog t, string? text = "great")
    {
        var product = (await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id)).Product;
        var account = Guid.NewGuid();
        await Seed.EligibleAsync(t, account, product.Id);
        await Seed.ReviewerNameAsync(t, account, "Ann L.");
        await (await WriteReviewAsync(t, product.Id, account, new { rating = 4, text })).OkJsonAsync();
        return (product, account);
    }

    /// <summary>Fills <c>reviews:{p}</c> and <c>admin:reviews</c>.</summary>
    private static async Task FillReviewListsAsync(TestCatalog t, Guid product)
    {
        await (await ListReviewsAsync(t, product)).OkJsonAsync();
        await (await ListAdminReviewsAsync(t)).OkJsonAsync();
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.ReviewsKey(product)));
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.AdminReviewsKey));
    }

    private static async Task AssertReviewListsGoneAsync(TestCatalog t, Guid product)
    {
        await GoneAsync(t, CatalogCache.ReviewsKey(product));
        await GoneAsync(t, CatalogCache.AdminReviewsKey);
    }

    [Fact]
    public async Task Admin_get_product_hit_then_miss_metrics()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, _) = await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id);
        using var metrics = new MetricCapture(t.Services);

        await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync();
        await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync();

        Assert.Equal(1, metrics.Count("catalog_read_seconds", ("endpoint", "admin_get_product"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("catalog_read_seconds", ("endpoint", "admin_get_product"), ("cache", "hit")));
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.AdminProductKey(product.Id)));
    }

    [Fact]
    public async Task Admin_get_product_serves_cache_until_write()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        var (product, _) = await Seed.ProductAsync(t, category.Id, name: "Old name");
        var key = CatalogCache.AdminProductKey(product.Id);
        Assert.Equal("Old name", (await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync()).GetProperty("name").GetString());

        await using (var db = t.NewDb())
            await db.Products.Where(p => p.Id == product.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Direct name"), Ct);
        Assert.Equal("Old name", (await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync()).GetProperty("name").GetString());

        var body = new { categoryId = category.Id, name = "API name", slug = product.Slug, descriptionMd = "", specs = Array.Empty<object>(), serialized = false, coverageMonths = 0, version = "1" };
        await (await t.SendAsync(HttpMethod.Put, $"{Admin}/products/{product.Id}", body, Manager)).OkJsonAsync();
        await GoneAsync(t, key);
        Assert.Equal("API name", (await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Create_image_upload_and_lock_and_cleanup_drop_admin_product()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, skus) = await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id);
        var key = CatalogCache.AdminProductKey(product.Id);
        async Task FillAsync()
        {
            await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync();
            Assert.True(await t.Redis.KeyExistsAsync(key));
        }

        await FillAsync();
        var created = await (await t.SendAsync(HttpMethod.Post, $"{Admin}/products/{product.Id}/images", new { contentType = "image/png", altText = "front" }, Manager)).OkJsonAsync();
        await GoneAsync(t, key);

        await FillAsync();
        await t.Internal.LockSkuForStockAsync(new LockSkuForStockRequest { SkuId = skus[0].Id.ToString() }, cancellationToken: Ct).ResponseAsync;
        await GoneAsync(t, key);

        await FillAsync();
        await using (var db = t.NewDb())
            await db.Database.ExecuteSqlAsync($"UPDATE product_images SET created_at = now() - interval '25 hours' WHERE id = {Guid.Parse(created.GetProperty("imageId").GetString()!)}", Ct);
        Assert.Equal(1, await ActivatorUtilities.CreateInstance<ImageCleanupJob>(t.Services).RunOnceAsync(Ct));
        await GoneAsync(t, key);
    }

    [Fact]
    public async Task Admin_list_products_dropped_by_create_product()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        await Seed.ProductAsync(t, category.Id);
        Assert.Equal(1, (await (await ListAdminProductsAsync(t)).OkJsonAsync()).GetProperty("items").GetArrayLength());
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.AdminProductsKey));

        var body = new { categoryId = category.Id, kind = "physical", name = "New", slug = "new", descriptionMd = "", specs = Array.Empty<object>(), serialized = false, coverageMonths = 0 };
        await (await t.SendAsync(HttpMethod.Post, $"{Admin}/products", body, Manager)).OkJsonAsync();

        await GoneAsync(t, CatalogCache.AdminProductsKey);
        Assert.Equal(2, (await (await ListAdminProductsAsync(t)).OkJsonAsync()).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Admin_list_reviews_and_list_reviews_dropped_by_text_only_edit()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, account) = await ReviewedProductAsync(t);
        await FillReviewListsAsync(t, product.Id);

        await (await WriteReviewAsync(t, product.Id, account, new { rating = 4, text = "edited", version = 1 })).OkJsonAsync();

        await AssertReviewListsGoneAsync(t, product.Id);
        Assert.Equal("edited", (await (await ListReviewsAsync(t, product.Id)).OkJsonAsync()).GetProperty("reviews")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Delete_hidden_review_drops_review_lists()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, account) = await ReviewedProductAsync(t);
        var review = await (await ListAdminReviewsAsync(t)).OkJsonAsync();
        await (await t.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{review.GetProperty("items")[0].GetProperty("id").GetString()}/hide", new { reason = "spam" }, Support)).OkJsonAsync();
        await FillReviewListsAsync(t, product.Id);

        await (await t.SendAsync(HttpMethod.Delete, $"/api/reviews/{product.Id}", caller: TestCaller.Customer(account))).OkJsonAsync();

        await AssertReviewListsGoneAsync(t, product.Id);
        Assert.Equal(0, (await (await ListAdminReviewsAsync(t)).OkJsonAsync()).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task List_reviews_customer_variant_carries_my_review_and_is_per_user()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var product = (await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id)).Product;
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var reviewA = await Seed.ReviewAsync(t, product.Id, 5, accountId: a);
        var reviewB = await Seed.ReviewAsync(t, product.Id, 3, accountId: b);

        foreach (var (account, mine) in new[] { (a, reviewA), (b, reviewB), (a, reviewA) }) // the last read is a hit and must not leak B's review
        {
            var page = await (await ListReviewsAsync(t, product.Id, TestCaller.Customer(account))).OkJsonAsync();
            Assert.Equal(mine.Id.ToString(), page.GetProperty("myReview").GetProperty("id").GetString());
            Assert.Equal(2, page.GetProperty("reviews").GetArrayLength());
        }

        var customerKey = CatalogCache.ReviewsCustomerKey(product.Id);
        var fields = (await t.Redis.HashKeysAsync(customerKey)).Select(f => (string)f!).ToArray();
        Assert.Single(fields, f => f.StartsWith($"{a}:", StringComparison.Ordinal));
        Assert.Single(fields, f => f.StartsWith($"{b}:", StringComparison.Ordinal));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(customerKey))!.Value.TotalSeconds, 1, 60);
        Assert.False(await t.Redis.KeyExistsAsync(CatalogCache.ReviewsKey(product.Id)));

        var anonymous = await (await ListReviewsAsync(t, product.Id)).OkJsonAsync();
        Assert.False(anonymous.TryGetProperty("myReview", out _));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CatalogCache.ReviewsKey(product.Id)))!.Value.TotalSeconds, 61, 600);
    }

    [Fact]
    public async Task Account_deleted_consumer_drops_review_lists()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, account) = await ReviewedProductAsync(t);
        await FillReviewListsAsync(t, product.Id);
        Assert.Equal("Ann L.", (await (await ListReviewsAsync(t, product.Id)).OkJsonAsync()).GetProperty("reviews")[0].GetProperty("authorDisplay").GetString());

        await Consume.Async<AccountDeletedConsumer>(t, IdentityMessages.AccountDeleted, new AccountDeletedV1(account));

        await AssertReviewListsGoneAsync(t, product.Id);
        Assert.Equal("Former customer", (await (await ListReviewsAsync(t, product.Id)).OkJsonAsync()).GetProperty("reviews")[0].GetProperty("authorDisplay").GetString());
        Assert.Equal("Former customer", (await (await ListAdminReviewsAsync(t)).OkJsonAsync()).GetProperty("items")[0].GetProperty("authorDisplay").GetString());
    }

    [Fact]
    public async Task Launch_stage_change_drops_list_reviews()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var phone = await Seed.PhoneAsync(t, (await Seed.CategoryAsync(t)).Id);
        await (await ListReviewsAsync(t, phone.Product.Id)).OkJsonAsync();
        await (await ListAdminProductsAsync(t)).OkJsonAsync();
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.ReviewsKey(phone.Product.Id)));
        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.AdminProductsKey));

        var e = new LaunchStageChangedV1(Guid.NewGuid(), "announced", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(30),
            [new LaunchProductV1(phone.Product.Id, 2)], [.. phone.Skus.Select(s => new LaunchSkuV1(s.Id, s.ProductId))]);
        await Consume.Async<LaunchStageChangedConsumer>(t, LaunchMessages.StageChanged, e);

        await GoneAsync(t, CatalogCache.ReviewsKey(phone.Product.Id));
        await GoneAsync(t, CatalogCache.AdminProductsKey);
    }

    [Fact]
    public async Task Product_ttl_is_spread()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        var ttls = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var (product, _) = await Seed.ProductAsync(t, category.Id);
            await (await t.SendAsync(HttpMethod.Get, $"/api/catalog/products/{product.Id}")).OkJsonAsync();
            var ttl = (await t.Redis.KeyTimeToLiveAsync(CatalogCache.ProductKey(product.Id)))!.Value;
            Assert.InRange(ttl, TimeSpan.FromSeconds(538), TimeSpan.FromSeconds(600));
            ttls.Add(Math.Round(ttl.TotalSeconds));
        }
        Assert.True(ttls.Distinct().Count() > 1);
    }

    [Fact]
    public async Task Redis_down_new_reads_still_served()
    {
        await using var t = await TestCatalog.StartAsync(containers, o => o.Config["Catalog:Redis"] = "127.0.0.1:1,abortConnect=false,connectTimeout=200");
        var (product, account) = await ReviewedProductAsync(t);

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(product.Id.ToString(), (await (await GetAdminProductAsync(t, product.Id)).OkJsonAsync()).GetProperty("id").GetString());
            Assert.Equal(1, (await (await ListAdminProductsAsync(t)).OkJsonAsync()).GetProperty("items").GetArrayLength());
            Assert.Equal(1, (await (await ListAdminReviewsAsync(t)).OkJsonAsync()).GetProperty("items").GetArrayLength());
            Assert.Equal(1, (await (await ListReviewsAsync(t, product.Id)).OkJsonAsync()).GetProperty("reviews").GetArrayLength());
            Assert.Equal(1, (await (await ListReviewsAsync(t, product.Id, TestCaller.Customer(account))).OkJsonAsync()).GetProperty("reviews").GetArrayLength());
        }
    }

    /// <summary>
    /// Holds <c>ACCESS EXCLUSIVE</c> on <paramref name="table"/> while the requests start, so every miss that reaches Postgres waits on the lock
    /// (spec Layer 2). Asserts how many backends of this database wait, then releases and returns the responses.
    /// </summary>
    private static async Task<HttpResponseMessage[]> OverlapAsync(TestCatalog t, string table, int waiting, Func<Task<HttpResponseMessage>[]> start)
    {
        await using var conn = new NpgsqlConnection(t.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);
        async Task<long> WaitingAsync()
        {
            // Outside the lock's transaction: a transaction keeps the first pg_stat_activity snapshot it reads.
            await using var observer = new NpgsqlConnection(t.ConnectionString);
            await observer.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", observer);
            return (long)(await cmd.ExecuteScalarAsync(Ct))!;
        }

        Task<HttpResponseMessage>[] requests;
        try
        {
            await using (var lockCmd = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", conn, tx)) await lockCmd.ExecuteNonQueryAsync(Ct);
            requests = start();
            await Poll.UntilAsync(async () => await WaitingAsync() >= waiting, 10, $"{waiting} backends waiting on {table}");
            await Task.Delay(500, Ct); // a merge that failed would show its extra queries by now
            Assert.Equal(waiting, await WaitingAsync());
        }
        finally { await tx.CommitAsync(CancellationToken.None); } // always release, so a failed assertion cannot hang the module
        return await Task.WhenAll(requests);
    }

    private static Task<HttpResponseMessage>[] Send(TestCatalog t, string path, int times = 8) =>
        [.. Enumerable.Range(0, times).Select(_ => t.SendAsync(HttpMethod.Get, path))];

    private static async Task AssertSameBodiesAsync(HttpResponseMessage[] responses)
    {
        var bodies = new List<string>();
        foreach (var r in responses)
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode);
            bodies.Add(await r.Content.ReadAsStringAsync(Ct));
        }
        Assert.Single(bodies.Distinct());
    }

    [Fact]
    public async Task Concurrent_list_categories_misses_run_one_query()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await Seed.CategoryAsync(t);

        await AssertSameBodiesAsync(await OverlapAsync(t, "categories", 1, () => Send(t, "/api/catalog/categories")));

        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.CategoriesKey));
    }

    [Fact]
    public async Task Concurrent_get_product_misses_run_one_query()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, _) = await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id);

        await AssertSameBodiesAsync(await OverlapAsync(t, "products", 1, () => Send(t, $"/api/catalog/products/{product.Id}")));

        Assert.True(await t.Redis.KeyExistsAsync(CatalogCache.ProductKey(product.Id)));
    }

    [Fact]
    public async Task Concurrent_get_product_of_hidden_product_all_not_found()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var (product, _) = await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id, status: ProductStatuses.Draft);

        var responses = await OverlapAsync(t, "products", 1, () => Send(t, $"/api/catalog/products/{product.Id}"));

        Assert.All(responses, r => Assert.Equal(System.Net.HttpStatusCode.NotFound, r.StatusCode));
        Assert.False(await t.Redis.KeyExistsAsync(CatalogCache.ProductKey(product.Id)));
    }

    [Fact]
    public async Task Concurrent_search_misses_run_one_query()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id);
        using var metrics = new MetricCapture(t.Services);

        await AssertSameBodiesAsync(await OverlapAsync(t, "products", 1, () => Send(t, "/api/catalog/products")));

        Assert.Equal(1, metrics.Count("search_seconds"));
        Assert.Single(await t.Redis.Multiplexer.GetServers()[0].KeysAsync(t.Redis.Database, "search:*").ToListAsync(Ct));
    }

    [Fact]
    public async Task Redis_down_concurrent_searches_merge_on_request_hash()
    {
        await using var t = await TestCatalog.StartAsync(containers, o => o.Config["Catalog:Redis"] = "127.0.0.1:1,abortConnect=false,connectTimeout=200");
        await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id);

        // The merge proof is the waiting count: 8 identical + 1 other → 2 queries, not 9. search_seconds is not pinned: with Redis down each
        // request first spends the Redis timeout on its version GET, and one that gets past it after the load ended runs (and times) its own query.
        var responses = await OverlapAsync(t, "products", 2, () => [.. Send(t, "/api/catalog/products"), .. Send(t, "/api/catalog/products?pageSize=5", 1)]);

        Assert.All(responses, r => Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode));
    }
}
