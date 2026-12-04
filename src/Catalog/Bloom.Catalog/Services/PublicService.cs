using System.Diagnostics;
using Bloom.Catalog.Caching;
using Bloom.Catalog.Context;
using Bloom.Catalog.Data;
using Bloom.Catalog.Domain;
using Bloom.Catalog.Errors;
using Bloom.Catalog.Observability;
using Bloom.Catalog.Storage;
using Bloom.Catalog.Validation;
using Bloom.Catalog.V1;
using Bloom.Shared.Caching;
using Bloom.Shared.Paging;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Category = Bloom.Catalog.V1.Category;

namespace Bloom.Catalog.Services;

/// <summary>A category as every response shows it.</summary>
internal sealed record CategoryItem(Guid Id, Guid? ParentId, string Name, string Slug, int SortOrder, long Version)
{
    public static CategoryItem From(Data.Category c) => new(c.Id, c.ParentId, c.Name, c.Slug, c.SortOrder, c.Version);
}

/// <summary>LLD 08-catalog §3 component <c>Public API</c>; anonymous callers allowed.</summary>
public sealed class PublicService(CatalogDbContext db, CatalogCache cache, ReadCache reads, CatalogMetrics metrics, ProductViews views, ImageStore images) : CatalogPublic.CatalogPublicBase
{
    public override async Task<ListCategoriesResponse> ListCategories(Empty request, ServerCallContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var (tree, failed) = await cache.GetAsync(CatalogCache.CategoriesKey, ListCategoriesResponse.Parser);
        var hit = tree is not null;
        tree ??= await cache.LoadOnceAsync(CatalogCache.CategoriesKey, ListCategoriesResponse.Parser, async () =>
        {
            var rows = await db.Categories.AsNoTracking()
                .Select(c => new CategoryItem(c.Id, c.ParentId, c.Name, c.Slug, c.SortOrder, c.Version)).ToListAsync(context.CancellationToken);
            var byParent = rows.Where(c => c.ParentId is not null).ToLookup(c => c.ParentId!.Value);
            return new ListCategoriesResponse
            {
                Categories =
                {
                    InOrder(rows.Where(c => c.ParentId is null)).Select(top =>
                    {
                        var category = ToProto(top);
                        category.Children.AddRange(InOrder(byParent[top.Id]).Select(ToProto));
                        return category;
                    }),
                },
            };
        }, failed ? null : CatalogCache.CategoriesKey, context.CancellationToken);
        metrics.Read("list_categories", hit, Stopwatch.GetElapsedTime(started).TotalSeconds);
        return tree!;
    }

    public override async Task<ProductView> GetProduct(GetProductRequest request, ServerCallContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var ct = context.CancellationToken;
        Guid? id = request.Id != ""
            ? Guid.TryParse(request.Id, out var parsed) ? parsed : null
            : await db.Products.AsNoTracking().Where(p => p.Slug == request.Slug).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(ct);

        ProductView? view = null;
        var hit = false;
        if (id is { } productId)
        {
            var key = CatalogCache.ProductKey(productId);
            var (cached, failed) = await cache.GetAsync(key, ProductView.Parser);
            hit = cached is not null;
            view = cached ?? await cache.LoadOnceAsync(key, ProductView.Parser, () => views.LoadPublicAsync(productId, ct), failed ? null : key, ct);
        }
        metrics.Read("get_product", hit, Stopwatch.GetElapsedTime(started).TotalSeconds);
        return view ?? throw CatalogErrors.NotFoundError("Product");
    }

    public override async Task<ListReviewsResponse> ListReviews(ListReviewsRequest request, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        var size = Inputs.PageSize(request.PageSize, 20, 50);
        var after = Inputs.After(request.PageToken, "reviews"); // a bad token fails before the cache
        if (!Guid.TryParse(request.ProductId, out var productId)) throw CatalogErrors.NotFoundError("Product");
        var field = ReadCache.Field(request);

        // The hidden-product NOT_FOUND is thrown by the loader, so it is never cached.
        async Task<ListReviewsResponse> Load(Guid? customerId)
        {
            var product = await db.Products.AsNoTracking().Where(p => p.Id == productId)
                .Select(p => new { p.Kind, p.LaunchStage, p.Status }).SingleOrDefaultAsync(ct);
            if (product is null || !Visibility.IsPublic(product.Kind, product.LaunchStage, product.Status)) throw CatalogErrors.NotFoundError("Product");

            var visible = db.Reviews.AsNoTracking().Where(r => r.ProductId == productId && r.Status == ReviewStatuses.Visible);
            // The leading bound comes first so the index is sought, not scanned past the skipped rows.
            if (after is var (at, id)) visible = visible.Where(r => r.CreatedAt <= at && (r.CreatedAt < at || r.Id.CompareTo(id) < 0));
            var rows = await visible.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
                .Take(size + 1).Select(r => new PublicReviewRow(r.Id, r.ProductId, r.Rating, r.Text, r.AuthorDisplay, r.CreatedAt, r.UpdatedAt, r.Version)).ToListAsync(ct);
            var response = new ListReviewsResponse();
            response.Reviews.AddRange(rows.Take(size).Select(CustomerService.ToProto));
            if (rows.Count > size) response.NextPageToken = PageToken.Encode("reviews", rows[size - 1].CreatedAt, rows[size - 1].Id);
            // The caller's own review, whatever its status, so they can edit it (owner item 5).
            if (customerId is { } accountId
                && await db.Reviews.AsNoTracking().Where(r => r.ProductId == productId && r.AccountId == accountId)
                    .Select(r => new PublicReviewRow(r.Id, r.ProductId, r.Rating, r.Text, r.AuthorDisplay, r.CreatedAt, r.UpdatedAt, r.Version)).SingleOrDefaultAsync(ct) is { } mine)
                response.MyReview = CustomerService.ToProto(mine);
            return response;
        }

        // Only a customer's page carries my_review, so only it is per user (R4); anonymous and staff callers share one entry.
        return Caller.TryFrom(context) is { UserType: "customer" } caller
            ? await reads.GetOrLoadFieldAsync("list_reviews", CatalogCache.ReviewsCustomerKey(productId), $"{caller.UserId}:{field}",
                ListReviewsResponse.Parser, ReadCache.PerUser, () => Load(caller.UserId))
            : await reads.GetOrLoadFieldAsync("list_reviews", CatalogCache.ReviewsKey(productId), field,
                ListReviewsResponse.Parser, ReadCache.Shared, () => Load(null));
    }

    private static readonly string[] Sorts = ["relevance", "price_asc", "price_desc", "newest", "rating"];

    public override async Task<SearchProductsResponse> SearchProducts(SearchProductsRequest request, ServerCallContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var ct = context.CancellationToken;
        var size = Inputs.PageSize(request.PageSize, 24, 48);
        var sort = request.Sort == "" ? "relevance" : request.Sort;
        if (!Sorts.Contains(sort)) throw CatalogErrors.Validation("sort", $"sort must be one of {string.Join(", ", Sorts)}.");
        var categoryId = request.CategoryId == "" ? (Guid?)null
            : Guid.TryParse(request.CategoryId, out var parsed) ? parsed : throw CatalogErrors.Validation("category_id", "category_id must be a UUID.");
        var optionIds = request.OptionValueIds
            .Select(id => Guid.TryParse(id, out var g) ? g : throw CatalogErrors.Validation("option_value_ids", "option_value_ids must be UUIDs."))
            .Distinct().Order().ToArray();
        var q = request.Q.Trim();
        var after = DecodeAfter(request.PageToken, sort, q != ""); // before the cache lookup, so a bad token never reads it

        // The canonical request is the cache key: defaults applied, ids sorted.
        var canonical = new SearchProductsRequest
        {
            Q = q, CategoryId = categoryId?.ToString() ?? "", Sort = sort, PageToken = request.PageToken, PageSize = size,
            OptionValueIds = { optionIds.Select(g => g.ToString()) },
        };
        if (request.HasPriceMin) canonical.PriceMin = request.PriceMin;
        if (request.HasPriceMax) canonical.PriceMax = request.PriceMax;

        var version = await cache.CatalogVersionAsync();
        var key = version is { } v ? CatalogCache.SearchKey(v, canonical) : null;
        var (result, failed) = key is null ? new CacheRead<SearchProductsResponse>(null, true) : await cache.GetAsync(key, SearchProductsResponse.Parser);
        var hit = result is not null;
        // Redis down: no key, so equal requests merge on the request hash instead.
        result ??= await cache.LoadOnceAsync(key ?? $"search:{ReadCache.Field(canonical)}", SearchProductsResponse.Parser, async () =>
        {
            var queryStarted = Stopwatch.GetTimestamp();
            var loaded = await QueryAsync(canonical, categoryId, optionIds, after, ct);
            metrics.Search(Stopwatch.GetElapsedTime(queryStarted).TotalSeconds); // times the query, which only the leader runs
            return loaded;
        }, failed ? null : key, ct);
        metrics.Read("search_products", hit, Stopwatch.GetElapsedTime(started).TotalSeconds);
        return result!;
    }

    /// <summary>
    /// The keys of the last row that a <c>page_token</c> carries, ending in the id; null for the first page. Relevance with text ranks,
    /// so its token has one key more than without text (where it sorts as <c>newest</c>, ruling P3).
    /// </summary>
    private static object?[]? DecodeAfter(string token, string sort, bool ranked)
    {
        if (token == "") return null;
        System.Type[] types = sort switch
        {
            "price_asc" or "price_desc" => [typeof(long?), typeof(Guid)],
            "rating" => [typeof(int), typeof(int), typeof(Guid)],
            "relevance" when ranked => [typeof(float), typeof(DateTimeOffset?), typeof(Guid)],
            _ => [typeof(DateTimeOffset?), typeof(Guid)],
        };
        try { return PageToken.Decode(token, $"search:{sort}", types); }
        catch (InvalidPageTokenException) { throw CatalogErrors.Validation("page_token", PageToken.InvalidMessage); }
    }

    /// <summary>
    /// The predicate for the rows strictly after <paramref name="after"/> under the <c>ORDER BY</c> (NULLS LAST, then <c>p.id</c>) of the two
    /// sorts without an index, rating and relevance with text, from the spec's <c>After(i)</c>; <paramref name="p"/> turns a value into a
    /// parameter placeholder. The indexed sorts seek with <see cref="QueryAsync"/>'s two bounded queries instead.
    /// </summary>
    private static string SeekAfter(string sort, string tsquery, object?[] after, Func<object, string> p)
    {
        string? V(int i) => after[i] is { } value ? p(value) : null;
        (string Sql, bool Nullable, string? Value)[] keys = sort switch
        {
            // The ratio is null when the count is 0, as the column's is.
            "rating" => [("p.rating_sum::numeric / NULLIF(p.rating_count, 0)", true, (int)after[1]! == 0 ? null : $"{p(after[0]!)}::numeric / NULLIF({p(after[1]!)}, 0)"),
                ("p.rating_count", false, V(1))],
            _ => [($"ts_rank_cd(p.search_vector, {tsquery})", false, V(0)), ("p.published_at", true, V(1))],
        };
        return After(0);

        string After(int i)
        {
            if (i == keys.Length) return $"p.id > {p(after[^1]!)}";
            var (sql, nullable, v) = keys[i];
            return v is null
                ? $"({sql} IS NULL AND {After(i + 1)})"
                : $"({sql} < {v} OR ({sql} = {v} AND {After(i + 1)}){(nullable ? $" OR {sql} IS NULL" : "")})";
        }
    }

    private sealed class CardRow
    {
        public Guid Id { get; set; }
        public string Slug { get; set; } = "";
        public string Name { get; set; } = "";
        public long? MinPriceCents { get; set; }
        public int RatingSum { get; set; }
        public int RatingCount { get; set; }
        public string? ImageKey { get; set; }
        public string? LaunchStage { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public float? Rank { get; set; }
    }

    /// <summary>08-catalog §6.2 and plan R19; <paramref name="r"/> is the canonical request, <paramref name="after"/> its decoded token.</summary>
    private async Task<SearchProductsResponse> QueryAsync(SearchProductsRequest r, Guid? categoryId, Guid[] optionIds, object?[]? after, CancellationToken ct)
    {
        var result = new SearchProductsResponse();

        // Option values group by type name, case-insensitively, across products (owner item 4); an unknown id can match nothing.
        var chosen = optionIds.Length == 0 ? [] : await (
            from v in db.OptionValues.AsNoTracking() where optionIds.Contains(v.Id)
            join t in db.OptionTypes.AsNoTracking() on v.OptionTypeId equals t.Id
            select new { v.Id, t.Name }).ToListAsync(ct);
        if (chosen.Count != optionIds.Length) return result;

        var args = new List<object>();
        string P(object value) { args.Add(value); return $"{{{args.Count - 1}}}"; }

        var where = new List<string> { Visibility.PublicProductSql };
        string? tsquery = null;
        if (r.Q != "")
        {
            tsquery = $"websearch_to_tsquery('english', {P(r.Q)})";
            where.Add($"(numnode({tsquery}) = 0 OR p.search_vector @@ {tsquery})"); // a query of only stop words filters nothing (§8)
        }
        if (categoryId is { } category)
        {
            var id = P(category);
            where.Add($"p.category_id IN (SELECT c.id FROM categories c WHERE c.id = {id} OR c.parent_id = {id})");
        }
        if (r.HasPriceMin) where.Add($"p.min_price_cents >= {P(r.PriceMin)}");
        if (r.HasPriceMax) where.Add($"p.min_price_cents <= {P(r.PriceMax)}");
        if (chosen.Count > 0)
            where.Add("EXISTS (SELECT 1 FROM skus s WHERE s.product_id = p.id AND s.active " + string.Concat(
                chosen.GroupBy(c => c.Name.ToLowerInvariant()).Select(g =>
                    $"AND EXISTS (SELECT 1 FROM sku_option_values o WHERE o.sku_id = s.id AND o.option_value_id = ANY({P(g.Select(c => c.Id).ToArray())})) ")) + ")");

        var order = r.Sort switch
        {
            "price_asc" => "p.min_price_cents ASC NULLS LAST",
            "price_desc" => "p.min_price_cents DESC NULLS LAST",
            "rating" => "p.rating_sum::numeric / NULLIF(p.rating_count, 0) DESC NULLS LAST, p.rating_count DESC",
            "relevance" when tsquery is not null => $"ts_rank_cd(p.search_vector, {tsquery}) DESC, p.published_at DESC NULLS LAST",
            _ => "p.published_at DESC NULLS LAST", // newest; relevance without text
        };
        var rank = r.Sort == "relevance" && tsquery is not null ? $"ts_rank_cd(p.search_vector, {tsquery})" : "NULL::real"; // SqlQueryRaw needs every column

        // The filters plus an optional seek predicate, in the sort's order. Only constants and numbered placeholders are concatenated into
        // the SQL; every value travels as a parameter.
        async Task<List<CardRow>> FetchAsync(string? seek, int limit)
        {
            var pageSql = $"""
                SELECT p.id AS "Id", p.slug AS "Slug", p.name AS "Name", p.min_price_cents AS "MinPriceCents", p.rating_sum AS "RatingSum",
                  p.rating_count AS "RatingCount", p.launch_stage AS "LaunchStage", p.published_at AS "PublishedAt", {rank} AS "Rank",
                  (SELECT i.storage_key FROM product_images i WHERE i.product_id = p.id AND i.status = 'ready' ORDER BY i.position, i.id LIMIT 1) AS "ImageKey"
                FROM products p WHERE {string.Join(" AND ", seek is null ? where : where.Append(seek))}
                ORDER BY {order}, p.id
                LIMIT {P(limit)}
                """;
            return await db.Database.SqlQueryRaw<CardRow>(pageSql, [.. args]).ToListAsync(ct);
        }

        var size1 = r.PageSize + 1;
        List<CardRow> rows;
        if (after is null) rows = await FetchAsync(null, size1);
        else if (r.Sort == "rating" || (tsquery is not null && r.Sort == "relevance")) rows = await FetchAsync(SeekAfter(r.Sort, tsquery!, after, P), size1); // no index (G2): the full predicate
        else
        {
            // An indexed sort seeks on its leading key (spec G2): a bounded range first, then the nulls, which sort last. A cursor in the nulls
            // only has the nulls after it.
            var (key, desc) = r.Sort switch { "price_asc" => ("p.min_price_cents", false), "price_desc" => ("p.min_price_cents", true), _ => ("p.published_at", true) };
            var id = P(after[^1]!);
            if (after[0] is not { } value) rows = await FetchAsync($"{key} IS NULL AND p.id > {id}", size1);
            else
            {
                var at = P(value);
                rows = await FetchAsync($"{key} {(desc ? "<=" : ">=")} {at} AND ({key} {(desc ? "<" : ">")} {at} OR p.id > {id})", size1);
                if (rows.Count < size1) rows.AddRange(await FetchAsync($"{key} IS NULL", size1 - rows.Count));
            }
        }

        result.Items.AddRange(rows.Take(r.PageSize).Select(c =>
        {
            var card = new ProductCard
            {
                Id = c.Id.ToString(), Slug = c.Slug, Name = c.Name, RatingCount = c.RatingCount,
                RatingAverage = c.RatingCount == 0 ? 0 : (double)c.RatingSum / c.RatingCount,
                ImageUrl = c.ImageKey is null ? "" : images.PublicUrl(c.ImageKey), LaunchStage = c.LaunchStage ?? "",
            };
            if (c.MinPriceCents is { } min) card.MinPriceCents = min;
            return card;
        }));
        if (rows.Count > r.PageSize)
        {
            var last = rows[r.PageSize - 1];
            object?[] keys = r.Sort switch
            {
                "price_asc" or "price_desc" => [last.MinPriceCents, last.Id],
                "rating" => [last.RatingSum, last.RatingCount, last.Id],
                "relevance" when tsquery is not null => [last.Rank, last.PublishedAt, last.Id],
                _ => [last.PublishedAt, last.Id],
            };
            result.NextPageToken = PageToken.Encode($"search:{r.Sort}", keys);
        }
        return result;
    }

    internal static Category ToProto(CategoryItem c) => new()
    {
        Id = c.Id.ToString(),
        ParentId = c.ParentId?.ToString() ?? "",
        Name = c.Name,
        Slug = c.Slug,
        SortOrder = c.SortOrder,
        Version = c.Version,
    };

    private static IEnumerable<CategoryItem> InOrder(IEnumerable<CategoryItem> rows) =>
        rows.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id);
}
