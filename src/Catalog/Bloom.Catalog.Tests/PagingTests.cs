using System.Text.Json;
using System.Text.RegularExpressions;
using Bloom.Catalog.Caching;
using Bloom.Catalog.Data;
using Bloom.Catalog.Domain;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Catalog.Tests;

/// <summary>Cursor paging of <c>ListReviews</c>, <c>AdminListReviews</c> and <c>AdminListProducts</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Admin = "/api/admin/catalog";
    private static readonly TestCaller Support = TestCaller.Staff("support");
    private static readonly TestCaller Manager = TestCaller.Staff("catalog_manager");

    /// <summary>Inserts <paramref name="count"/> reviews of <paramref name="product"/> that all share one <c>created_at</c>, with random ids.</summary>
    private static async Task SeedTiedReviewsAsync(TestCatalog t, Guid product, int count, string status = ReviewStatuses.Visible)
    {
        var at = t.Clock.GetUtcNow();
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
            db.Reviews.Add(new Review
            {
                Id = Guid.NewGuid(), ProductId = product, AccountId = Guid.NewGuid(), AuthorDisplay = "Tied R.",
                Rating = 4, Status = status, CreatedAt = at, UpdatedAt = at,
            });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<(List<string> Ids, string Next, JsonElement Body)> GetPageAsync(
        TestCatalog t, string path, TestCaller? caller, int size, string token, string itemsField, string query = "")
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{path}?pageSize={size}&pageToken={Uri.EscapeDataString(token)}{query}", caller: caller);
        var body = await response.OkJsonAsync();
        return ([.. body.GetProperty(itemsField).EnumerateArray().Select(i => i.GetProperty("id").GetString()!)],
            body.TryGetProperty("nextPageToken", out var next) ? next.GetString()! : "", body);
    }

    /// <summary>Follows <c>nextPageToken</c> to the end at <paramref name="size"/>; returns the ids seen and the page sizes.</summary>
    private static async Task<(List<string> Ids, List<int> Sizes)> WalkAsync(
        TestCatalog t, string path, TestCaller? caller, int size, string itemsField, string query = "")
    {
        List<string> ids = [];
        List<int> sizes = [];
        var token = "";
        do
        {
            var (page, next, _) = await GetPageAsync(t, path, caller, size, token, itemsField, query);
            ids.AddRange(page);
            sizes.Add(page.Count);
            token = next;
        } while (token != "" && sizes.Count < 20); // a loop that never ends fails on the counts instead of hanging
        return (ids, sizes);
    }

    private static async Task<List<string>> SqlIdsAsync(TestCatalog t, FormattableString sql)
    {
        await using var db = t.NewDb();
        return [.. (await db.Database.SqlQuery<Guid>(sql).ToListAsync(Ct)).Select(id => id.ToString("D"))];
    }

    private static async Task AssertBadTokenAsync(TestCatalog t, string path, TestCaller caller, string token)
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{path}?pageToken={Uri.EscapeDataString(token)}", caller: caller);
        var info = await response.ExpectErrorAsync(400, "VALIDATION_FAILED");
        Assert.Equal("page_token", info.GetProperty("metadata").GetProperty("field").GetString());
        Assert.Contains(PageToken.InvalidMessage, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Reviews_walk_three_pages_and_my_review_on_each()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var product = (await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id)).Product;
        var account = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            t.Clock.Advance(TimeSpan.FromSeconds(1));
            await Seed.ReviewAsync(t, product.Id, 3);
        }
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        var mine = await Seed.ReviewAsync(t, product.Id, 1, ReviewStatuses.Hidden, account); // hidden: never in the list, always in my_review

        List<string> ids = [];
        List<int> sizes = [];
        var token = "";
        do
        {
            var (page, next, body) = await GetPageAsync(t, $"/api/catalog/products/{product.Id}/reviews", TestCaller.Customer(account), 2, token, "reviews");
            Assert.Equal(mine.Id.ToString(), body.GetProperty("myReview").GetProperty("id").GetString());
            ids.AddRange(page);
            sizes.Add(page.Count);
            token = next;
        } while (token != "" && sizes.Count < 20);

        Assert.Equal([2, 2, 1], sizes);
        Assert.Equal(await SqlIdsAsync(t, $"SELECT id AS \"Value\" FROM reviews WHERE status = 'visible' ORDER BY created_at DESC, id DESC"), ids); // newest first
    }

    [Fact]
    public async Task Reviews_page_size_default_20_max_50()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var product = (await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id)).Product;
        await SeedTiedReviewsAsync(t, product.Id, 21);
        var path = $"/api/catalog/products/{product.Id}/reviews";

        using var defaulted = await t.SendAsync(HttpMethod.Get, path);
        var body = await defaulted.OkJsonAsync();
        Assert.Equal(20, body.GetProperty("reviews").GetArrayLength());
        Assert.NotEqual("", body.GetProperty("nextPageToken").GetString());

        using var tooBig = await t.SendAsync(HttpMethod.Get, $"{path}?pageSize=51");
        var info = await tooBig.ExpectErrorAsync(400, "VALIDATION_FAILED");
        Assert.Equal("page_size", info.GetProperty("metadata").GetProperty("field").GetString());
    }

    [Fact]
    public async Task Admin_reviews_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var product = (await Seed.ProductAsync(t, (await Seed.CategoryAsync(t)).Id)).Product;
        await SeedTiedReviewsAsync(t, product.Id, 5);
        await SeedTiedReviewsAsync(t, product.Id, 2, ReviewStatuses.Hidden);

        var (all, allSizes) = await WalkAsync(t, $"{Admin}/reviews", Support, 2, "items");
        var (visible, visibleSizes) = await WalkAsync(t, $"{Admin}/reviews", Support, 2, "items", "&status=visible");

        Assert.Equal([2, 2, 2, 1], allSizes);
        Assert.Equal(await SqlIdsAsync(t, $"SELECT id AS \"Value\" FROM reviews ORDER BY created_at DESC, id DESC"), all);
        Assert.Equal([2, 2, 1], visibleSizes);
        Assert.Equal(await SqlIdsAsync(t, $"SELECT id AS \"Value\" FROM reviews WHERE status = 'visible' ORDER BY created_at DESC, id DESC"), visible);
    }

    [Fact]
    public async Task Admin_products_newest_updated_first_with_id_ascending_on_ties()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        List<Guid> products = [];
        for (var i = 0; i < 5; i++)
        {
            t.Clock.Advance(TimeSpan.FromMinutes(1));
            products.Add((await Seed.ProductAsync(t, category.Id, name: i is 1 or 2 or 3 ? $"Zephyr {i}" : $"Other {i}")).Product.Id);
        }
        var tied = DateTimeOffset.UnixEpoch.AddYears(60);
        await using (var db = t.NewDb())
            await db.Database.ExecuteSqlAsync($"UPDATE products SET updated_at = {tied} WHERE id IN ({products[1]}, {products[2]}, {products[3]})", Ct);

        var (all, allSizes) = await WalkAsync(t, $"{Admin}/products", Manager, 2, "items");
        var (matching, matchingSizes) = await WalkAsync(t, $"{Admin}/products", Manager, 2, "items", "&q=zEPHYR");

        Assert.Equal([2, 2, 1], allSizes);
        Assert.Equal(await SqlIdsAsync(t, $"SELECT id AS \"Value\" FROM products ORDER BY updated_at DESC, id ASC"), all);
        Assert.Equal([2, 1], matchingSizes);
        Assert.Equal(await SqlIdsAsync(t, $"SELECT id AS \"Value\" FROM products WHERE name LIKE 'Zephyr%' ORDER BY updated_at DESC, id ASC"), matching);
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var reviewsToken = PageToken.Encode("reviews", DateTimeOffset.UnixEpoch, Guid.NewGuid());

        await AssertBadTokenAsync(t, $"{Admin}/reviews", Support, reviewsToken);
        await AssertBadTokenAsync(t, $"{Admin}/products", Manager, PageToken.Encode("admin.reviews", DateTimeOffset.UnixEpoch, Guid.NewGuid()));
        await AssertBadTokenAsync(t, $"{Admin}/products", Manager, "!!!");
        await AssertBadTokenAsync(t, $"/api/catalog/products/{Guid.NewGuid()}/reviews", Support, "!!!"); // bad before the product is looked up
    }

    [Fact]
    public async Task Pages_are_separate_cache_fields()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        for (var i = 0; i < 3; i++) await Seed.ProductAsync(t, category.Id);

        var (_, next, _) = await GetPageAsync(t, $"{Admin}/products", Manager, 2, "", "items");
        await GetPageAsync(t, $"{Admin}/products", Manager, 2, next, "items");

        Assert.Equal(2, await t.Redis.HashLengthAsync(CatalogCache.AdminProductsKey));
    }

    [Fact]
    public void Public_index_sql_matches_query_sql() =>
        Assert.Equal(Visibility.PublicProductSql, Regex.Replace(Visibility.PublicProductIndexSql, @"\b(kind|launch_stage|status)\b", "p.$1"));
}
