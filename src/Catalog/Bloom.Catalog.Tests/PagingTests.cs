using System.Text.Json;
using System.Text.RegularExpressions;
using Bloom.Catalog.Caching;
using Bloom.Catalog.Data;
using Bloom.Catalog.Domain;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Catalog.Tests;

/// <summary>Cursor paging of <c>ListReviews</c>, <c>AdminListReviews</c>, <c>AdminListProducts</c> and <c>SearchProducts</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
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

    private static async Task AssertBadTokenAsync(TestCatalog t, string path, TestCaller? caller, string token)
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{path}{(path.Contains('?') ? '&' : '?')}pageToken={Uri.EscapeDataString(token)}", caller: caller);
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

    // ---- SearchProducts: one keyset per sort ----

    private const string Search = "/api/catalog/products";

    private const string RankOrder = "ts_rank_cd(p.search_vector, websearch_to_tsquery('english', 'gizmo')) DESC, p.published_at DESC NULLS LAST";

    /// <summary>The <c>ORDER BY</c> of each sort as the service writes it (relevance with <c>q=gizmo</c>), ending <c>p.id</c>.</summary>
    private static readonly Dictionary<string, string> OrderBy = new()
    {
        ["price_asc"] = "p.min_price_cents ASC NULLS LAST, p.id",
        ["price_desc"] = "p.min_price_cents DESC NULLS LAST, p.id",
        ["newest"] = "p.published_at DESC NULLS LAST, p.id",
        ["rating"] = "p.rating_sum::numeric / NULLIF(p.rating_count, 0) DESC NULLS LAST, p.rating_count DESC, p.id",
        ["relevance"] = $"{RankOrder}, p.id",
    };

    private static async Task<List<string>> SearchIdsAsync(TestCatalog t, string order, string where = "")
    {
        var sql = $"SELECT p.id AS \"Value\" FROM products p WHERE {Visibility.PublicProductSql}{where} ORDER BY {order}"; // constants and a Guid, no user input
        await using var db = t.NewDb();
        return [.. (await db.Database.SqlQueryRaw<Guid>(sql).ToListAsync(Ct))
            .Select(id => id.ToString("D"))];
    }

    private static async Task SetLaunchStageAsync(TestCatalog t, Guid id, string stage)
    {
        await using var db = t.NewDb();
        await db.Database.ExecuteSqlAsync($"UPDATE products SET launch_stage = {stage} WHERE id = {id}", Ct);
    }

    /// <summary>
    /// Seven public products named after "gizmo": two share price, <c>published_at</c> and rating; two have no active SKU (no price); two are
    /// public through a launch stage with no <c>published_at</c>; three have no review (rating count 0). Distinct ranks come from repeated words.
    /// </summary>
    private static async Task SeedSearchableAsync(TestCatalog t, Guid categoryId)
    {
        async Task<Guid> Add(string name, long[]? prices, int[] ratings, string status = ProductStatuses.Active)
        {
            var id = (await Seed.ProductAsync(t, categoryId, status, name: name, skuPrices: prices)).Product.Id;
            foreach (var rating in ratings) await Seed.ReviewAsync(t, id, rating);
            return id;
        }
        await Add("Gizmo A", [10_000], [5]);
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        await Add("Gizmo Gizmo B", [20_000], [4]);
        await Add("Gizmo Gizmo C", [20_000], [4]); // same price, published_at and rating as B
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        await Add("Gizmo D", [30_000], [3, 3]);
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        await Add("Gizmo E", [], []);
        await SetLaunchStageAsync(t, await Add("Gizmo F", null, [], ProductStatuses.Draft), LaunchStages.Announced);
        await SetLaunchStageAsync(t, await Add("Gizmo G", [], [], ProductStatuses.Draft), LaunchStages.PreorderOpen);
    }

    [Theory]
    [InlineData("price_asc")]
    [InlineData("price_desc")]
    [InlineData("newest")]
    [InlineData("rating")]
    [InlineData("relevance")]
    public async Task Search_sort_walks_all_pages_in_sql_order(string sort)
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await SeedSearchableAsync(t, (await Seed.CategoryAsync(t)).Id);

        var (ids, sizes) = await WalkAsync(t, Search, null, 3, "items", $"&sort={sort}&q=gizmo");

        Assert.Equal([3, 3, 1], sizes);
        Assert.Equal(await SearchIdsAsync(t, OrderBy[sort]), ids);
        Assert.Equal(7, ids.Distinct().Count());
    }

    [Fact]
    public async Task Relevance_without_q_walks_in_newest_order()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await SeedSearchableAsync(t, (await Seed.CategoryAsync(t)).Id);

        var (ids, sizes) = await WalkAsync(t, Search, null, 3, "items");

        Assert.Equal([3, 3, 1], sizes);
        Assert.Equal(await SearchIdsAsync(t, OrderBy["newest"]), ids);
    }

    [Theory]
    [InlineData("price_asc")]
    [InlineData("price_desc")]
    public async Task Price_sort_page_boundary_on_last_priced_product_continues_into_unpriced(string sort)
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        foreach (var price in new long[] { 10_000, 20_000, 30_000 }) await Seed.ProductAsync(t, category.Id, skuPrices: [price]);
        for (var i = 0; i < 2; i++) await Seed.ProductAsync(t, category.Id, skuPrices: []);
        var expected = await SearchIdsAsync(t, OrderBy[sort]);

        var (first, firstNext, _) = await GetPageAsync(t, Search, null, 3, "", "items", $"&sort={sort}");
        var (second, secondNext, _) = await GetPageAsync(t, Search, null, 3, firstNext, "items", $"&sort={sort}");
        await using var db = t.NewDb();
        var unpriced = await db.Products.Where(p => p.MinPriceCents == null).Select(p => p.Id.ToString("D")).ToListAsync(Ct);

        Assert.Equal(expected[..3], first);
        Assert.DoesNotContain(first, id => unpriced.Contains(id));
        Assert.Equal(expected[3..], second);
        Assert.Equal(unpriced.Order(), second.Order()); // exactly the two unpriced rows
        Assert.Equal("", secondNext);

        var (walked, sizes) = await WalkAsync(t, Search, null, 1, "items", $"&sort={sort}"); // a token made from an unpriced row continues inside the nulls
        Assert.Equal([1, 1, 1, 1, 1], sizes);
        Assert.Equal(expected, walked);
    }

    [Fact]
    public async Task Search_token_of_another_sort_is_refused()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await SeedSearchableAsync(t, (await Seed.CategoryAsync(t)).Id);
        var (_, priceToken, _) = await GetPageAsync(t, Search, null, 1, "", "items", "&sort=price_asc");
        var (_, rankToken, _) = await GetPageAsync(t, Search, null, 1, "", "items", "&q=gizmo"); // relevance with q: three values

        await AssertBadTokenAsync(t, $"{Search}?sort=newest", null, priceToken);
        await AssertBadTokenAsync(t, $"{Search}?sort=price_desc", null, priceToken);
        await AssertBadTokenAsync(t, Search, null, rankToken); // relevance token reused without q (ruling P3)
        await AssertBadTokenAsync(t, $"{Search}?q=gizmo", null, (await GetPageAsync(t, Search, null, 1, "", "items")).Next); // and the reverse
        await AssertBadTokenAsync(t, $"{Search}?sort=price_asc", null, "!!!");
    }

    [Fact]
    public async Task Search_filters_apply_on_the_walk()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var wanted = await Seed.CategoryAsync(t);
        var other = await Seed.CategoryAsync(t);
        foreach (var price in new long[] { 5_000, 10_000, 15_000, 20_000, 25_000, 30_000 })
        {
            await Seed.ProductAsync(t, wanted.Id, skuPrices: [price]);
            await Seed.ProductAsync(t, other.Id, skuPrices: [price]);
        }

        var (ids, sizes) = await WalkAsync(t, Search, null, 2, "items", $"&sort=price_desc&categoryId={wanted.Id}&priceMin=10000&priceMax=25000");

        Assert.Equal([2, 2], sizes);
        Assert.Equal(await SearchIdsAsync(t, OrderBy["price_desc"], $" AND p.category_id = '{wanted.Id}' AND p.min_price_cents BETWEEN 10000 AND 25000"), ids);
    }

    [Fact]
    public async Task Search_pages_are_separate_cache_entries()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        var category = await Seed.CategoryAsync(t);
        for (var i = 0; i < 3; i++) await Seed.ProductAsync(t, category.Id);
        using var metrics = new MetricCapture(t.Services);

        var (first, next, _) = await GetPageAsync(t, Search, null, 2, "", "items");
        var (second, _, _) = await GetPageAsync(t, Search, null, 2, next, "items");
        var (firstAgain, _, _) = await GetPageAsync(t, Search, null, 2, "", "items");
        var (secondAgain, _, _) = await GetPageAsync(t, Search, null, 2, next, "items");

        Assert.Equal(first, firstAgain);
        Assert.Equal(second, secondAgain);
        Assert.Empty(first.Intersect(second));
        Assert.Equal(2, metrics.Count("catalog_read_seconds", ("endpoint", "search_products"), ("cache", "miss")));
        Assert.Equal(2, metrics.Count("catalog_read_seconds", ("endpoint", "search_products"), ("cache", "hit")));
    }

    [Fact]
    public void Public_index_sql_matches_query_sql() =>
        Assert.Equal(Visibility.PublicProductSql, Regex.Replace(Visibility.PublicProductIndexSql, @"\b(kind|launch_stage|status)\b", "p.$1"));
}
