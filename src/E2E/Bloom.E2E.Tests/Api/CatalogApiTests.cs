using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Catalog routes through the gateway (LLD 08 §5, §6, §11; LLD 07 §5.1). Each test makes its own categories and products with a unique suffix,
/// and finds them by category or by a unique word, so the suite can run twice on one stack. Admin calls use the shared admin (role <c>admin</c>);
/// the other staff roles are invited where a test is about roles.
///
/// Reviews: a review needs a delivered purchase (REV-R01), which only the order flow can make, so the happy review path (PUT create and edit,
/// DELETE, the "my review" of ListReviews, hide and unhide of a real review, C-09, C-10, C-11) is in the flow tests (Task 10). Here: the refusal for a
/// customer with no delivered purchase (C-08), the validation, the NOT_FOUND cases, the roles, and the moderation routes with unknown ids.
///
/// Not reachable black-box, so not tested here:
/// - GetPricing, GetSku and LockSkuForStock (internal gRPC, no HTTP route): C-05 and the NOT_FOUND of the last two. LockSkuForStock is proved through
///   a goods receipt (C-01 here).
/// - C-06 and C-07 and the stage-order guard (launch events): the launch flow tests.
/// - The daily job that deletes pending images older than 24 h (§6.7), the read path when Redis is down (§6.3), the audit message
///   <c>identity.staff-action-recorded.v1</c>, and the review-name snapshot (needs a review).
/// - ErrorInfo of a caller without <c>x-bloom-user-id</c>: the gateway always sets it.
/// - Validation of the routes whose request is only an id or a flag (AdminGetProduct, Publish/Archive/Reactivate, SetSkuActive, ConfirmImage, DeleteImage):
///   a malformed id is NOT_FOUND there, and that is tested.
/// </summary>
public sealed class CatalogApiTests
{
    private const string Admin = "/api/admin/catalog";
    private const string Origin = "http://127.0.0.1:9000";

    private static readonly HttpClient Storage = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    // 1x1 transparent PNG.
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    // ---- (b) no token and (c) wrong kind of caller, per route ----

    /// <summary>Every admin route of the catalog (LLD 07 §5.1: catalog manager and admin; review moderation: support and admin).</summary>
    private static readonly (string Method, string Path, bool Moderation)[] AdminRoutes =
    [
        ("POST", "/categories", false),
        ("PUT", "/categories/{id}", false),
        ("GET", "/products", false),
        ("GET", "/products/{id}", false),
        ("POST", "/products", false),
        ("PUT", "/products/{id}", false),
        ("PUT", "/products/{id}/options", false),
        ("PUT", "/products/{id}/eligibility", false),
        ("POST", "/products/{id}/publish", false),
        ("POST", "/products/{id}/archive", false),
        ("POST", "/products/{id}/reactivate", false),
        ("POST", "/products/{id}/skus", false),
        ("PUT", "/skus/{id}", false),
        ("PUT", "/skus/{id}/price", false),
        ("PUT", "/skus/{id}/active", false),
        ("POST", "/products/{id}/images", false),
        ("POST", "/images/{id}/confirm", false),
        ("PUT", "/products/{id}/images/order", false),
        ("DELETE", "/images/{id}", false),
        ("GET", "/reviews", true),
        ("POST", "/reviews/{id}/hide", true),
        ("POST", "/reviews/{id}/unhide", true),
    ];

    private static readonly (string Method, string Path)[] CustomerRoutes = [("PUT", "/api/reviews/{id}"), ("DELETE", "/api/reviews/{id}")];

    public static IEnumerable<object[]> AdminRouteRows => AdminRoutes.Select(r => new object[] { r.Method, r.Path });

    public static IEnumerable<object[]> CustomerRouteRows => CustomerRoutes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(AdminRouteRows))]
    public async Task AdminRoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(CustomerRouteRows))]
    public async Task ReviewRoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(AdminRouteRows))]
    public async Task CustomerCannotUseAdminRoutes(string method, string path) // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [MemberData(nameof(CustomerRouteRows))]
    public async Task StaffCannotUseReviewRoutes(string method, string path) // LLD 07 §5.1: /api/reviews is for customers
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Fact]
    public async Task WarehouseCannotUseAnyCatalogAdminRoute() // LLD 07 §5.1: warehouse is in neither group
    {
        Stack.Require();
        var warehouse = await Users.StaffAsync("warehouse");
        foreach (var (method, path, _) in AdminRoutes)
        {
            using var response = await warehouse.Http.SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    [Fact]
    public async Task CatalogManagerManagesTheCatalogButCannotModerateReviews() // LLD 07 §5.1, LLD 08 §5.1
    {
        Stack.Require();
        var manager = await Users.StaffAsync("catalog_manager");
        var category = await NewCategoryAsync(manager);
        var product = await CreateProductAsync(manager, Id(category));
        Assert.Equal("draft", product.GetProperty("status").GetString());
        Assert.Equal(1, (await manager.Http.GetJsonAsync($"{Admin}/products?categoryId={Id(category)}")).GetProperty("total").GetInt32());

        foreach (var (method, path, _) in AdminRoutes.Where(r => r.Moderation))
        {
            using var response = await manager.Http.SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    [Fact]
    public async Task SupportModeratesReviewsButCannotManageTheCatalog() // LLD 07 §5.1, LLD 08 §5.1 HideReview, AdminListReviews
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        await support.Http.GetJsonAsync($"{Admin}/reviews"); // 200
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{Guid.NewGuid()}/hide", new { reason = "abusive" })).ExpectErrorAsync(404, "NOT_FOUND"); // past the role check
        await (await support.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{Guid.NewGuid()}/unhide", new { reason = "restored" })).ExpectErrorAsync(404, "NOT_FOUND");

        foreach (var (method, path, _) in AdminRoutes.Where(r => !r.Moderation))
        {
            using var response = await support.Http.SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    // ---- categories (CAT-R01) ----

    [Fact]
    public async Task CategoriesCreateUpdateAndListAsTree() // CAT-R01, LLD 08 §5.1 ListCategories, CreateCategory, UpdateCategory
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var top = await NewCategoryAsync(admin);
        var sub = await NewCategoryAsync(admin, Id(top));
        Assert.Equal(Id(top).ToString(), sub.GetProperty("parentId").GetString());

        var tree = await Poll.UntilAsync(
            async () => Items(await anon.GetJsonAsync("/api/catalog/categories"), "categories"),
            all => all.Any(c => Id(c) == Id(top)),
            "the new category in the public tree");
        var node = tree.Single(c => Id(c) == Id(top));
        Assert.Contains(Items(node, "children"), c => Id(c) == Id(sub));
        Assert.DoesNotContain(tree, c => Id(c) == Id(sub)); // a sub-category is only inside its parent

        var renamed = await admin.Http.PutJsonAsync($"{Admin}/categories/{Id(top)}", CategoryBody(top, name: "Renamed " + Users.UniqueSuffix()));
        Assert.True(Long(renamed.GetProperty("version")) > Long(top.GetProperty("version")));
        await Poll.UntilAsync(
            async () => Items(await anon.GetJsonAsync("/api/catalog/categories"), "categories").Single(c => Id(c) == Id(top)).GetProperty("name").GetString(),
            name => name == renamed.GetProperty("name").GetString(),
            "the renamed category in the public tree");
    }

    [Fact]
    public async Task CategoryErrors() // CAT-R01, C-02, LLD 08 §5.3 CATEGORY_DEPTH, SLUG_TAKEN, VALIDATION_FAILED, NOT_FOUND; 00-reliability §9 version
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var top = await NewCategoryAsync(admin);
        var sub = await NewCategoryAsync(admin, Id(top));
        var suffix = Users.UniqueSuffix();

        // C-02: a third level, by create and by moving.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { parentId = Id(sub).ToString(), name = "Third", slug = "e2e-third-" + suffix })).ExpectErrorAsync(400, "CATEGORY_DEPTH");
        var other = await NewCategoryAsync(admin);
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Id(other)}", CategoryBody(other, parentId: Id(sub).ToString()))).ExpectErrorAsync(400, "CATEGORY_DEPTH");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Id(top)}", CategoryBody(top, parentId: Id(other).ToString()))).ExpectErrorAsync(400, "CATEGORY_DEPTH"); // it has a child

        // SLUG_TAKEN on create and on update.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { name = "Again", slug = top.GetProperty("slug").GetString() })).ExpectErrorAsync(409, "SLUG_TAKEN");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Id(other)}", CategoryBody(other, slug: top.GetProperty("slug").GetString()))).ExpectErrorAsync(409, "SLUG_TAKEN");

        // VALIDATION_FAILED names the field.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { name = "  ", slug = "e2e-x-" + suffix })).ExpectValidationAsync("name");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { name = new string('n', 101), slug = "e2e-x-" + suffix })).ExpectValidationAsync("name"); // doc-silent: code-only limit (owner item)
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { name = "Name", slug = "Not A Slug" })).ExpectValidationAsync("slug");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Id(other)}", CategoryBody(other, slug: "UPPER"))).ExpectValidationAsync("slug");

        // NOT_FOUND: unknown parent, unknown category.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/categories", new { parentId = Guid.NewGuid().ToString(), name = "Orphan", slug = "e2e-orphan-" + suffix })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Guid.NewGuid()}", new { name = "X", slug = "e2e-x-" + suffix, version = 1 })).ExpectErrorAsync(404, "NOT_FOUND");

        // A stale version conflicts, and the update of the current version still works.
        var first = await admin.Http.PutJsonAsync($"{Admin}/categories/{Id(other)}", CategoryBody(other, name: "First " + suffix));
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/categories/{Id(other)}", CategoryBody(other, name: "Second " + suffix))).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await admin.Http.PutJsonAsync($"{Admin}/categories/{Id(other)}", CategoryBody(first, name: "Second " + suffix));
    }

    // ---- products: create, read, update, list (CAT-R05, CAT-R06, LLD 08 §9) ----

    [Fact]
    public async Task ProductCreateReadUpdateAndRenderMarkdown() // LLD 08 §5.1 CreateProduct, UpdateProduct, AdminGetProduct; §9 Markdown without raw HTML
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var category = Id(await NewCategoryAsync(admin));
        var slug = "e2e-" + Users.UniqueSuffix();

        var created = await admin.Http.PostJsonAsync($"{Admin}/products", new
        {
            categoryId = category,
            kind = "physical",
            name = "E2E Phone",
            slug,
            descriptionMd = "**bold** text <script>alert(1)</script>",
            specs = new[] { new { group = "Display", items = new[] { new { label = "Size", value = "6.7 in" } } } },
        });
        Assert.Equal("draft", created.GetProperty("status").GetString());
        Assert.Equal("physical", created.GetProperty("kind").GetString());
        Assert.Equal(slug, created.GetProperty("slug").GetString());
        Assert.Contains("<strong>bold</strong>", created.GetProperty("descriptionHtml").GetString());
        Assert.DoesNotContain("<script>", created.GetProperty("descriptionHtml").GetString());
        Assert.Equal("**bold** text <script>alert(1)</script>", created.GetProperty("descriptionMd").GetString()); // the staff see the source
        var group = Assert.Single(Items(created, "specs"));
        Assert.Equal("Display", group.GetProperty("group").GetString());
        Assert.Equal("6.7 in", Assert.Single(Items(group, "items")).GetProperty("value").GetString());

        var read = await admin.Http.GetJsonAsync($"{Admin}/products/{Id(created)}");
        Assert.Equal(created.GetProperty("version").GetRawText(), read.GetProperty("version").GetRawText());
        Assert.False(read.GetProperty("serializedLocked").GetBoolean());

        var updated = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(created)}", ProductBody(created, name: "E2E Phone 2", descriptionMd: "plain"));
        Assert.Equal("E2E Phone 2", updated.GetProperty("name").GetString());
        Assert.True(Long(updated.GetProperty("version")) > Long(created.GetProperty("version")));
        Assert.Contains("plain", updated.GetProperty("descriptionHtml").GetString());
    }

    [Fact]
    public async Task ProductErrors() // LLD 08 §5.3 SLUG_TAKEN, VALIDATION_FAILED, NOT_FOUND; CAT-R06; 00-reliability §9 version
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var category = Id(await NewCategoryAsync(admin));
        var product = await CreateProductAsync(admin, category);
        var other = await CreateProductAsync(admin, category);
        var suffix = Users.UniqueSuffix();

        // VALIDATION_FAILED names the field.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, kind: "bundle"))).ExpectValidationAsync("kind");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, name: " "))).ExpectValidationAsync("name");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, slug: "Bad Slug"))).ExpectValidationAsync("slug");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, descriptionMd: new string('d', 20_001)))).ExpectValidationAsync("description_md");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, coverageMonths: 12))).ExpectValidationAsync("coverage_months"); // a physical product has no coverage
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, kind: "warranty_plan", coverageMonths: 0))).ExpectValidationAsync("coverage_months");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, kind: "warranty_plan", coverageMonths: 121))).ExpectValidationAsync("coverage_months"); // doc-silent: code-only limit (owner item)
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, kind: "warranty_plan", coverageMonths: 12, serialized: true))).ExpectValidationAsync("serialized");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}", ProductBody(product, slug: "UPPER"))).ExpectValidationAsync("slug");

        // NOT_FOUND: unknown category, unknown product, a malformed id.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(Guid.NewGuid()))).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}", ProductBody(product, categoryId: Guid.NewGuid()))).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products/not-a-guid")).ExpectErrorAsync(404, "NOT_FOUND");

        // SLUG_TAKEN on create and update.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products", NewProduct(category, slug: product.GetProperty("slug").GetString()))).ExpectErrorAsync(409, "SLUG_TAKEN");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(other)}", ProductBody(other, slug: product.GetProperty("slug").GetString()))).ExpectErrorAsync(409, "SLUG_TAKEN");

        // A stale version conflicts, the current one works.
        var first = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(product)}", ProductBody(product, name: "First " + suffix));
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}", ProductBody(product, name: "Second " + suffix))).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await admin.Http.PutJsonAsync($"{Admin}/products/{Id(product)}", ProductBody(first, name: "Second " + suffix));
    }

    [Fact]
    public async Task AdminListFiltersPagesAndSortsNewestUpdatedFirst() // LLD 08 §5.1 AdminListProducts
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var category = Id(await NewCategoryAsync(admin));
        var first = await CreateProductAsync(admin, category);
        var second = await CreateProductAsync(admin, category);
        var sku = await CreateSkuAsync(admin, first);
        await CreateSkuAsync(admin, second);
        var published = await PublishAsync(admin, second);
        await admin.Http.PutJsonAsync($"{Admin}/products/{Id(first)}", ProductBody(await GetAdminAsync(admin, Id(first)), description: "touched")); // updated last, so listed first

        var all = await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}");
        Assert.Equal(2, all.GetProperty("total").GetInt32());
        Assert.Equal([Id(first), Id(second)], Items(all).Select(Id));
        var summary = Items(all)[1];
        Assert.Equal("active", summary.GetProperty("status").GetString());
        Assert.Equal("physical", summary.GetProperty("kind").GetString());
        Assert.Equal(published.GetProperty("version").GetRawText(), summary.GetProperty("version").GetRawText());

        Assert.Equal([Id(second)], Items(await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&status=active")).Select(Id));
        Assert.Equal([Id(first)], Items(await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&status=draft")).Select(Id));
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&status=archived")));
        // q: case-insensitive contains on name, slug or any SKU code.
        Assert.Equal([Id(first)], Items(await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&q={sku.GetProperty("code").GetString()!.ToLowerInvariant()}")).Select(Id));
        Assert.Equal([Id(second)], Items(await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&q={second.GetProperty("slug").GetString()!.ToUpperInvariant()}")).Select(Id));
        // Paging.
        var page = await admin.Http.GetJsonAsync($"{Admin}/products?categoryId={category}&page=2&pageSize=1");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal([Id(second)], Items(page).Select(Id));

        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products?status=bogus")).ExpectValidationAsync("status");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products?categoryId=nope")).ExpectValidationAsync("category_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/products?page=-1")).ExpectValidationAsync("page");
    }

    [Fact]
    public async Task SerializedFlagLocksAtTheFirstGoodsReceipt() // CAT-R14, CR-03, C-01, LLD 08 §5.3 SERIALIZED_LOCKED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (productId, _) = await Shop.ProductAsync(admin, stock: 1);
        var product = await GetAdminAsync(admin, productId);
        Assert.True(product.GetProperty("serializedLocked").GetBoolean(), "the first receipt must lock the flag");

        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{productId}", ProductBody(product, serialized: true))).ExpectErrorAsync(400, "SERIALIZED_LOCKED");
        // The same flag value is not a change, so the update still works.
        await admin.Http.PutJsonAsync($"{Admin}/products/{productId}", ProductBody(product, description: "after the lock"));

        // Before any receipt the flag is free to change.
        var fresh = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));
        var flipped = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(fresh)}", ProductBody(fresh, serialized: true));
        Assert.True(flipped.GetProperty("serialized").GetBoolean());
    }

    // ---- lifecycle (CAT-R12, CAT-R13, LLD 08 §6.1) ----

    [Fact]
    public async Task ProductLifecycleDraftActiveArchivedActive() // CAT-R12, LLD 08 §6.1, §5.3 PUBLISH_INCOMPLETE, INVALID_LIFECYCLE
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var draft = await CreateProductAsync(admin, category);
        var slug = draft.GetProperty("slug").GetString()!;
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/by-slug/{slug}")).ExpectErrorAsync(404, "NOT_FOUND"); // a draft is invisible

        // Publish needs an active SKU with a price.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/publish", new { version = draft.GetProperty("version") })).ExpectErrorAsync(400, "PUBLISH_INCOMPLETE");
        var sku = await CreateSkuAsync(admin, draft);
        // Only draft → active is allowed from draft.
        draft = await GetAdminAsync(admin, Id(draft));
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/archive", new { version = draft.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/reactivate", new { version = draft.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");

        var active = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(draft)}/publish", new { version = draft.GetProperty("version") });
        Assert.Equal("active", active.GetProperty("status").GetString());
        Assert.True(active.TryGetProperty("publishedAt", out _), "publishing sets published_at");
        await VisibleAsync(anon, slug, true);
        var view = await anon.GetJsonAsync($"/api/catalog/products/by-slug/{slug}");
        Assert.Equal(Id(draft).ToString(), view.GetProperty("id").GetString());
        Assert.Equal(Id(sku).ToString(), Assert.Single(Items(view, "skus")).GetProperty("id").GetString());
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/publish", new { version = active.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/reactivate", new { version = active.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");

        var archived = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(draft)}/archive", new { version = active.GetProperty("version") });
        Assert.Equal("archived", archived.GetProperty("status").GetString());
        await VisibleAsync(anon, slug, false); // CAT-R12: hidden from browsing
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Id(draft)}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/archive", new { version = archived.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(draft)}/publish", new { version = archived.GetProperty("version") })).ExpectErrorAsync(400, "INVALID_LIFECYCLE");
        Assert.Equal("archived", (await GetAdminAsync(admin, Id(draft))).GetProperty("status").GetString()); // CAT-R13: never deleted

        var back = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(draft)}/reactivate", new { version = archived.GetProperty("version") });
        Assert.Equal("active", back.GetProperty("status").GetString());
        await VisibleAsync(anon, slug, true);
    }

    [Fact]
    public async Task LifecycleWithAStaleVersionConflicts() // 00-reliability §7.6, §9; LLD 08 §7
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var product = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));
        await CreateSkuAsync(admin, product);
        var stale = (await GetAdminAsync(admin, Id(product))).GetProperty("version");
        await admin.Http.PutJsonAsync($"{Admin}/products/{Id(product)}", ProductBody(await GetAdminAsync(admin, Id(product)), description: "newer"));

        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/publish", new { version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var active = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/publish", new { version = (await GetAdminAsync(admin, Id(product))).GetProperty("version") });
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/archive", new { version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var archived = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/archive", new { version = active.GetProperty("version") });
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/reactivate", new { version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/reactivate", new { version = archived.GetProperty("version") });
    }

    // ---- options, SKUs and prices (CAT-R02 to CAT-R04, CAT-R08) ----

    [Fact]
    public async Task OptionsAndSkus() // CAT-R02, CAT-R03, C-03, LLD 08 §5.3 DUPLICATE_COMBINATION, SKU_CODE_TAKEN, VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var product = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));
        var options = await SetOptionsAsync(admin, product);
        var storage = Items(options, "options")[0];
        var color = Items(options, "options")[1];
        Assert.Equal("Storage", storage.GetProperty("name").GetString());
        var (s256, s512) = (Items(storage, "values")[0].GetProperty("id").GetString()!, Items(storage, "values")[1].GetProperty("id").GetString()!);
        var (black, white) = (Items(color, "values")[0].GetProperty("id").GetString()!, Items(color, "values")[1].GetProperty("id").GetString()!);

        var sku = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 99_900, optionValueIds = new[] { s256, black } });
        Assert.True(sku.GetProperty("active").GetBoolean(), "new SKUs are active");
        Assert.Equal(99_900, Long(sku.GetProperty("priceCents")));
        Assert.Equal([s256, black], sku.GetProperty("optionValueIds").EnumerateArray().Select(v => v.GetString()!));
        await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 109_900, optionValueIds = new[] { s512, white } });

        // CAT-R03 / C-03: the combination exists once; a code is unique.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 1000, optionValueIds = new[] { s256, black } })).ExpectErrorAsync(409, "DUPLICATE_COMBINATION");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = sku.GetProperty("code").GetString(), priceCents = 1000, optionValueIds = new[] { s256, white } })).ExpectErrorAsync(409, "SKU_CODE_TAKEN");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 1000, optionValueIds = new[] { s256 } })).ExpectValidationAsync("option_value_ids");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 1000, optionValueIds = new[] { Guid.NewGuid().ToString(), black } })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = "lower", priceCents = 1000, optionValueIds = new[] { s256, white } })).ExpectValidationAsync("code");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/skus", new { code = Code(), priceCents = 0, optionValueIds = new[] { s256, white } })).ExpectValidationAsync("price_cents");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Guid.NewGuid()}/skus", new { code = Code(), priceCents = 1000 })).ExpectErrorAsync(404, "NOT_FOUND");

        var listed = await GetAdminAsync(admin, Id(product));
        Assert.Equal(2, Items(listed, "skus").Length);
        Assert.Equal(99_900, Long(listed.GetProperty("minPriceCents"))); // the lowest active price
    }

    [Fact]
    public async Task OptionErrors() // CAT-R02, LLD 08 §5.3 VALIDATION_FAILED, NOT_FOUND; 00-reliability §9 version
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var product = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));
        var version = product.GetProperty("version");

        var duplicateTypes = new[] { new { name = "Color", values = new[] { new { value = "Red" } } }, new { name = "color", values = new[] { new { value = "Blue" } } } };
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/options", new { optionTypes = duplicateTypes, version })).ExpectValidationAsync("option_types");
        var emptyType = new[] { new { name = "Color", values = Array.Empty<object>() } };
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/options", new { optionTypes = emptyType, version })).ExpectValidationAsync("option_types");
        var duplicateValues = new[] { new { name = "Color", values = new[] { new { value = "Red" }, new { value = "red" } } } };
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/options", new { optionTypes = duplicateValues, version })).ExpectValidationAsync("option_types");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Guid.NewGuid()}/options", new { optionTypes = Array.Empty<object>(), version })).ExpectErrorAsync(404, "NOT_FOUND");

        var set = await SetOptionsAsync(admin, product);
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/options", new { optionTypes = new[] { new { name = "Other", values = new[] { new { value = "A" } } } }, version }))
            .ExpectErrorAsync(409, "CONCURRENCY_CONFLICT"); // the version before the first successful call
        Assert.Equal(2, Items(set, "options").Length);

        // A warranty plan has no options.
        var plan = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)), kind: "warranty_plan", coverageMonths: 12);
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(plan)}/options", new { optionTypes = new[] { new { name = "Storage", values = new[] { new { value = "256" } } } }, version = plan.GetProperty("version") })).ExpectValidationAsync("option_types");
    }

    [Fact]
    public async Task SkuPriceCodeAndActiveChangesWithVersions() // CAT-R04, CAT-R08, C-04, LLD 08 §5.1 UpdateSku, SetSkuPrice, SetSkuActive, §6.3
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var (product, sku, other) = await TwoSkuProductAsync(admin, Id(await NewCategoryAsync(admin)), 50_000, 60_000);
        var slug = product.GetProperty("slug").GetString()!;
        Assert.Equal(50_000, Long((await PublicAsync(anon, slug)).GetProperty("minPriceCents"))); // warms the cache

        // C-04: a price change shows on the product page.
        var repriced = await admin.Http.PutJsonAsync($"{Admin}/skus/{Id(sku)}/price", new { priceCents = 45_000, version = sku.GetProperty("version") });
        Assert.Equal(45_000, Long(repriced.GetProperty("priceCents")));
        Assert.True(Long(repriced.GetProperty("version")) > Long(sku.GetProperty("version")));
        await Poll.UntilAsync(async () => Long((await PublicAsync(anon, slug)).GetProperty("minPriceCents")), price => price == 45_000, "the new price on the product page");
        // A stale price update conflicts and changes nothing.
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}/price", new { priceCents = 1_000, version = sku.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}/price", new { priceCents = -5, version = repriced.GetProperty("version") })).ExpectValidationAsync("price_cents");

        // The code changes with the current version, and a taken code is refused.
        var recoded = await admin.Http.PutJsonAsync($"{Admin}/skus/{Id(sku)}", new { code = Code(), version = repriced.GetProperty("version") });
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}", new { code = Code(), version = repriced.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}", new { code = other.GetProperty("code").GetString(), version = recoded.GetProperty("version") })).ExpectErrorAsync(409, "SKU_CODE_TAKEN");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}", new { code = "no good", version = recoded.GetProperty("version") })).ExpectValidationAsync("code");
        Assert.Equal(recoded.GetProperty("code").GetString(), (await admin.Http.GetJsonAsync($"{Admin}/products/{Id(product)}")).GetProperty("skus").EnumerateArray().Single(s => Id(s) == Id(sku)).GetProperty("code").GetString());

        // An inactive SKU is hidden from the page and stays in the admin view.
        var inactive = await admin.Http.PutJsonAsync($"{Admin}/skus/{Id(sku)}/active", new { active = false, version = recoded.GetProperty("version") });
        Assert.False(inactive.TryGetProperty("active", out var flag) && flag.GetBoolean());
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/skus/{Id(sku)}/active", new { active = true, version = recoded.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        var view = await Poll.UntilAsync(async () => await PublicAsync(anon, slug), v => Items(v, "skus").Length == 1, "the inactive SKU to leave the page");
        Assert.Equal(Id(other).ToString(), Items(view, "skus")[0].GetProperty("id").GetString());
        Assert.Equal(60_000, Long(view.GetProperty("minPriceCents")));
        Assert.Equal(2, Items(await GetAdminAsync(admin, Id(product)), "skus").Length);
        var active = await admin.Http.PutJsonAsync($"{Admin}/skus/{Id(sku)}/active", new { active = true, version = inactive.GetProperty("version") });
        Assert.True(active.GetProperty("active").GetBoolean());
    }

    // ---- warranty plans (CAT-R06, CAT-R07) ----

    [Fact]
    public async Task WarrantyPlanShowsOnlyInsideAnEligibleDevicesPage() // CAT-R07, LLD 08 §5.1 SetPlanEligibility, §6.1, §6.2
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var (device, _) = await PublishedAsync(admin, category, 90_000);
        var (otherDevice, _) = await PublishedAsync(admin, category, 90_000);
        var plan = await CreateProductAsync(admin, category, kind: "warranty_plan", coverageMonths: 24);
        var planSku = await CreateSkuAsync(admin, plan, 12_900);
        plan = await PublishAsync(admin, plan);
        Assert.Equal(24, plan.GetProperty("coverageMonths").GetInt32());

        var linked = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = new[] { Id(device).ToString() }, version = plan.GetProperty("version") });
        Assert.Equal([Id(device).ToString()], linked.GetProperty("eligibleProductIds").EnumerateArray().Select(e => e.GetString()!));

        var view = await Poll.UntilAsync(async () => await PublicAsync(anon, device.GetProperty("slug").GetString()!), v => Items(v, "warrantyPlans").Length == 1, "the plan on the device page");
        var shown = Items(view, "warrantyPlans")[0];
        Assert.Equal(Id(plan).ToString(), shown.GetProperty("productId").GetString());
        Assert.Equal(Id(planSku).ToString(), shown.GetProperty("skuId").GetString());
        Assert.Equal(12_900, Long(shown.GetProperty("priceCents")));
        Assert.Equal(24, shown.GetProperty("coverageMonths").GetInt32());
        Assert.Empty(Items(await PublicAsync(anon, otherDevice.GetProperty("slug").GetString()!), "warrantyPlans")); // not eligible there

        // §6.1: a plan has no public page; §6.2: and no place in search.
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/by-slug/{plan.GetProperty("slug").GetString()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Id(plan)}")).ExpectErrorAsync(404, "NOT_FOUND");
        var search = await anon.GetJsonAsync($"/api/catalog/products?categoryId={category}");
        Assert.Equal(2, search.GetProperty("total").GetInt32());
        Assert.DoesNotContain(Items(search), c => Id(c) == Id(plan));

        // Replacing the set removes the plan from the page.
        var cleared = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = Array.Empty<string>(), version = linked.GetProperty("version") });
        Assert.Empty(Items(cleared, "eligibleProductIds"));
        await Poll.UntilAsync(async () => Items(await PublicAsync(anon, device.GetProperty("slug").GetString()!), "warrantyPlans").Length, n => n == 0, "the plan to leave the device page");
    }

    [Fact]
    public async Task PlanEligibilityErrors() // LLD 08 §5.3 VALIDATION_FAILED (plan eligibility pointing at a non-physical product), NOT_FOUND; 00-reliability §9
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var category = Id(await NewCategoryAsync(admin));
        var device = await CreateProductAsync(admin, category);
        var plan = await CreateProductAsync(admin, category, kind: "warranty_plan", coverageMonths: 12);
        var otherPlan = await CreateProductAsync(admin, category, kind: "warranty_plan", coverageMonths: 12);

        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = new[] { Id(otherPlan).ToString() }, version = plan.GetProperty("version") })).ExpectValidationAsync("eligible_product_ids");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(device)}/eligibility", new { eligibleProductIds = new[] { Id(device).ToString() }, version = device.GetProperty("version") })).ExpectValidationAsync("plan_product_id"); // only a plan has eligible products
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = new[] { Guid.NewGuid().ToString() }, version = plan.GetProperty("version") })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Guid.NewGuid()}/eligibility", new { eligibleProductIds = Array.Empty<string>(), version = 1 })).ExpectErrorAsync(404, "NOT_FOUND");

        var linked = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = new[] { Id(device).ToString() }, version = plan.GetProperty("version") });
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(plan)}/eligibility", new { eligibleProductIds = Array.Empty<string>(), version = plan.GetProperty("version") })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        Assert.Single(Items(linked, "eligibleProductIds"));
    }

    // ---- images (LLD 08 §6.7, C-13) ----

    [Fact]
    public async Task ImageUploadConfirmPublishes() // LLD 08 §6.7, §6.3 (confirm bumps the cache), §5.1 CreateImageUpload, ConfirmImage, ReorderImages, DeleteImage
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var (product, sku) = await PublishedAsync(admin, category);
        var slug = product.GetProperty("slug").GetString()!;
        Assert.Empty(Items(await PublicAsync(anon, slug), "images"));

        // 1 to 3: a presigned PUT for exactly this key and type, upload, confirm.
        var first = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/images", new { contentType = "image/png", altText = "front" });
        var key = first.GetProperty("storageKey").GetString()!;
        Assert.StartsWith($"products/{Id(product)}/", key);
        Assert.EndsWith(".png", key);
        var pending = Items(await GetAdminAsync(admin, Id(product)), "images");
        Assert.Equal("pending", Assert.Single(pending).GetProperty("status").GetString());
        Assert.Empty(Items(await PublicAsync(anon, slug), "images")); // a pending image is not shown

        using (var put = await PutBytesAsync(first, "image/png", Png)) Assert.True(put.IsSuccessStatusCode, $"upload answered {(int)put.StatusCode}");
        var confirmed = await admin.Http.PostJsonAsync($"{Admin}/images/{first.GetProperty("imageId").GetString()}/confirm");
        Assert.Equal("ready", confirmed.GetProperty("status").GetString());
        Assert.EndsWith(key, confirmed.GetProperty("url").GetString());
        Assert.Equal("front", confirmed.GetProperty("altText").GetString());

        // The confirmed image is public: on the page, and as the first image of the search card.
        var view = await Poll.UntilAsync(async () => await PublicAsync(anon, slug), v => Items(v, "images").Length == 1, "the confirmed image on the product page");
        var shown = Items(view, "images")[0];
        Assert.EndsWith(key, shown.GetProperty("url").GetString());
        Assert.Equal("front", shown.GetProperty("altText").GetString());
        var card = await Poll.UntilAsync(
            async () => Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={category}")).Single(c => Id(c) == Id(product)),
            c => c.TryGetProperty("imageUrl", out var url) && (url.GetString() ?? "").EndsWith(key),
            "the image on the search card");
        Assert.Equal(Id(product).ToString(), card.GetProperty("id").GetString());

        // A second image bound to the SKU; ReorderImages must list every image of the product.
        var second = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/images", new { skuId = Id(sku).ToString(), contentType = "image/webp", altText = "side" });
        using (var put = await PutBytesAsync(second, "image/webp", Png)) Assert.True(put.IsSuccessStatusCode);
        var secondImage = await admin.Http.PostJsonAsync($"{Admin}/images/{second.GetProperty("imageId").GetString()}/confirm");
        Assert.Equal(Id(sku).ToString(), secondImage.GetProperty("skuId").GetString());
        string[] order = [second.GetProperty("imageId").GetString()!, first.GetProperty("imageId").GetString()!];
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/images/order", new { imageIds = order[..1] })).ExpectValidationAsync("image_ids");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/images/order", new { imageIds = new[] { order[0], order[0] } })).ExpectValidationAsync("image_ids");
        var reordered = await admin.Http.PutJsonAsync($"{Admin}/products/{Id(product)}/images/order", new { imageIds = order });
        Assert.Equal(order, Items(reordered, "images").Select(Id).Select(g => g.ToString()));
        await Poll.UntilAsync(async () => Items(await PublicAsync(anon, slug), "images").Select(Id).Select(g => g.ToString()).ToArray(), ids => ids.SequenceEqual(order), "the new order on the product page");

        // Delete: gone from the admin and the public views.
        await admin.Http.DeleteAsync($"{Admin}/images/{second.GetProperty("imageId").GetString()}");
        Assert.Equal([first.GetProperty("imageId").GetString()], Items(await GetAdminAsync(admin, Id(product)), "images").Select(i => i.GetProperty("id").GetString()));
        await Poll.UntilAsync(async () => Items(await PublicAsync(anon, slug), "images").Length, n => n == 1, "the deleted image to leave the page");
        await (await admin.Http.SendAsync(HttpMethod.Delete, $"{Admin}/images/{second.GetProperty("imageId").GetString()}")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task ImageErrors() // C-13, LLD 08 §5.3 IMAGE_INVALID, NOT_FOUND, VALIDATION_FAILED; §6.7
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var product = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));

        // Wrong type.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/images", new { contentType = "image/gif" })).ExpectErrorAsync(400, "IMAGE_INVALID");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/images", new { contentType = "" })).ExpectErrorAsync(400, "IMAGE_INVALID");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/images", new { contentType = "image/png", altText = new string('a', 301) })).ExpectValidationAsync("alt_text"); // doc-silent: code-only limit (owner item)
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Guid.NewGuid()}/images", new { contentType = "image/png" })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/products/{Id(product)}/images", new { skuId = Guid.NewGuid().ToString(), contentType = "image/png" })).ExpectErrorAsync(404, "NOT_FOUND");

        // Confirm without an upload: the object is missing.
        var empty = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/images", new { contentType = "image/jpeg" });
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/images/{empty.GetProperty("imageId").GetString()}/confirm")).ExpectErrorAsync(400, "IMAGE_INVALID");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/images/{Guid.NewGuid()}/confirm")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/images/not-a-guid/confirm")).ExpectErrorAsync(404, "NOT_FOUND");

        // C-13: 6 MB. Storage cannot cap a presigned PUT, so confirm refuses it; if storage itself refused the upload, that is the other documented outcome.
        var big = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/images", new { contentType = "image/png" });
        using (var put = await PutBytesAsync(big, "image/png", new byte[6 * 1024 * 1024]))
            if (put.IsSuccessStatusCode)
                await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/images/{big.GetProperty("imageId").GetString()}/confirm")).ExpectErrorAsync(400, "IMAGE_INVALID");

        // Reordering a product with no ready image still has to list every (pending) image.
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Id(product)}/images/order", new { imageIds = Array.Empty<string>() })).ExpectValidationAsync("image_ids");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/products/{Guid.NewGuid()}/images/order", new { imageIds = Array.Empty<string>() })).ExpectErrorAsync(404, "NOT_FOUND");
    }

    // ---- unknown ids, per route ----

    [Fact]
    public async Task UnknownIdsAreNotFoundOnEveryAdminRoute() // LLD 08 §5.3 NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var routes = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Put, "/categories/{0}", new { name = "X", slug = "e2e-x", version = 1 }),
            (HttpMethod.Get, "/products/{0}", null),
            (HttpMethod.Put, "/products/{0}", new { categoryId = Guid.NewGuid(), name = "X", slug = "e2e-x", descriptionMd = "d", version = 1 }),
            (HttpMethod.Put, "/products/{0}/options", new { optionTypes = Array.Empty<object>(), version = 1 }),
            (HttpMethod.Put, "/products/{0}/eligibility", new { eligibleProductIds = Array.Empty<string>(), version = 1 }),
            (HttpMethod.Post, "/products/{0}/publish", new { version = 1 }),
            (HttpMethod.Post, "/products/{0}/archive", new { version = 1 }),
            (HttpMethod.Post, "/products/{0}/reactivate", new { version = 1 }),
            (HttpMethod.Post, "/products/{0}/skus", new { code = "E2E-X", priceCents = 100 }),
            (HttpMethod.Put, "/skus/{0}", new { code = "E2E-X", version = 1 }),
            (HttpMethod.Put, "/skus/{0}/price", new { priceCents = 100, version = 1 }),
            (HttpMethod.Put, "/skus/{0}/active", new { active = true, version = 1 }),
            (HttpMethod.Post, "/products/{0}/images", new { contentType = "image/png" }),
            (HttpMethod.Post, "/images/{0}/confirm", null),
            (HttpMethod.Put, "/products/{0}/images/order", new { imageIds = Array.Empty<string>() }),
            (HttpMethod.Delete, "/images/{0}", null),
        };
        foreach (var (method, path, body) in routes)
            foreach (var id in new[] { Guid.NewGuid().ToString(), "not-a-guid" })
            {
                using var response = await admin.Http.SendAsync(method, Admin + string.Format(path, id), body);
                await response.ExpectErrorAsync(404, "NOT_FOUND");
            }
    }

    // ---- public browsing (CAT-R09, CAT-R15, LLD 08 §6.2) ----

    [Fact]
    public async Task SearchFiltersByCategoryPriceAndPagesAndSorts() // CAT-R09, LLD 08 §6.2, §5.1 SearchProducts
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var top = await NewCategoryAsync(admin);
        var sub = await NewCategoryAsync(admin, Id(top));
        var (cheap, _) = await PublishedAsync(admin, Id(sub), 10_000);
        var (dear, _) = await PublishedAsync(admin, Id(sub), 30_000);
        var (mid, _) = await PublishedAsync(admin, Id(top), 20_000);
        var draft = await CreateProductAsync(admin, Id(top)); // not visible
        await CreateSkuAsync(admin, draft, 5_000);

        var byTop = await Poll.UntilAsync(async () => await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}"), r => r.GetProperty("total").GetInt32() == 3, "all three products under the top category");
        Assert.Equal(1, byTop.GetProperty("page").GetInt32());
        Assert.Equal(24, byTop.GetProperty("pageSize").GetInt32()); // the default
        Assert.DoesNotContain(Items(byTop), c => Id(c) == Id(draft));
        var card = Items(byTop).Single(c => Id(c) == Id(mid));
        Assert.Equal(mid.GetProperty("slug").GetString(), card.GetProperty("slug").GetString());
        Assert.Equal(20_000, Long(card.GetProperty("minPriceCents")));
        Assert.Equal(0, card.GetProperty("ratingCount").GetInt32());
        Assert.Equal([Id(cheap), Id(dear)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(sub)}&sort=price_asc")).Select(Id)); // the sub-category alone

        Assert.Equal([Id(cheap), Id(mid), Id(dear)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&sort=price_asc")).Select(Id));
        Assert.Equal([Id(dear), Id(mid), Id(cheap)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&sort=price_desc")).Select(Id));
        Assert.Equal([Id(mid), Id(dear), Id(cheap)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&sort=newest")).Select(Id));
        Assert.Equal(3, (await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&sort=rating")).GetProperty("total").GetInt32());
        Assert.Equal([Id(mid)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&priceMin=15000&priceMax=25000")).Select(Id));
        Assert.Equal([Id(mid), Id(dear)], Items(await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&priceMin=20000&sort=price_asc")).Select(Id));

        var page = await anon.GetJsonAsync($"/api/catalog/products?categoryId={Id(top)}&sort=price_asc&page=2&pageSize=2");
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        Assert.Equal(2, page.GetProperty("page").GetInt32());
        Assert.Equal(2, page.GetProperty("pageSize").GetInt32());
        Assert.Equal([Id(dear)], Items(page).Select(Id));
    }

    [Fact]
    public async Task SearchMatchesTextAndOptionValues() // CAT-R09, C-12, LLD 08 §6.2 (name and option values are in the search vector; option values: same type ORed, types ANDed on one SKU)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var word = Word();

        var phone = await CreateProductAsync(admin, category, name: $"{word} Pro Max");
        var options = await SetOptionsAsync(admin, phone);
        var storage = Items(options, "options")[0];
        var color = Items(options, "options")[1];
        string[] storageIds = Items(storage, "values").Select(v => v.GetProperty("id").GetString()!).ToArray(); // 256, 512
        string[] colorIds = Items(color, "values").Select(v => v.GetProperty("id").GetString()!).ToArray(); // Black, White
        await CreateSkuAsync(admin, phone, 99_900, [storageIds[0], colorIds[0]]); // 256 + Black
        await CreateSkuAsync(admin, phone, 109_900, [storageIds[1], colorIds[1]]); // 512 + White
        phone = await PublishAsync(admin, phone);

        var small = await CreateProductAsync(admin, category, name: $"{word} Pro Max"); // same words, no "256" anywhere
        await CreateSkuAsync(admin, small, 50_000);
        await PublishAsync(admin, small);

        // C-12: "pro max 256" finds the phone whose option values hold 256, and not the other.
        var found = await Poll.UntilAsync(
            async () => Items(await anon.GetJsonAsync($"/api/catalog/products?q={word}%20pro%20max%20256")).Select(Id).ToArray(),
            ids => ids.Length > 0, "the text search to find the product");
        Assert.Equal([Id(phone)], found);
        Assert.Equal(2, (await anon.GetJsonAsync($"/api/catalog/products?q={word}%20pro%20max")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await anon.GetJsonAsync($"/api/catalog/products?q={word}%20pro%20max%20nosuchterm")).GetProperty("total").GetInt32());

        string Filter(params string[] ids) => $"/api/catalog/products?categoryId={category}&" + string.Join("&", ids.Select(i => "optionValueIds=" + i));
        Assert.Equal([Id(phone)], Items(await anon.GetJsonAsync(Filter(storageIds[0], colorIds[0]))).Select(Id)); // 256 + Black: one SKU has both
        Assert.Equal([Id(phone)], Items(await anon.GetJsonAsync(Filter(storageIds[0], storageIds[1], colorIds[0]))).Select(Id)); // {256, 512} + Black
        Assert.Empty(Items(await anon.GetJsonAsync(Filter(storageIds[0], colorIds[1])))); // 256 + White: no single SKU
        Assert.Empty(Items(await anon.GetJsonAsync(Filter(Guid.NewGuid().ToString()))));

        // A query of only stop words filters nothing (§8).
        Assert.Equal(2, (await anon.GetJsonAsync($"/api/catalog/products?categoryId={category}&q=the%20and")).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task SearchRejectsBadInput() // CAT-R09, LLD 08 §5.3 VALIDATION_FAILED
    {
        Stack.Require();
        var anon = Users.Anonymous();
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products?sort=bogus")).ExpectValidationAsync("sort");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products?pageSize=49")).ExpectValidationAsync("page_size");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products?page=-1")).ExpectValidationAsync("page");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products?categoryId=nope")).ExpectValidationAsync("category_id");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products?optionValueIds=nope")).ExpectValidationAsync("option_value_ids");
    }

    [Fact]
    public async Task ArchivedAndDraftProductsLeaveSearchAndReturnWhenReactivated() // CAT-R12, LLD 08 §6.1, §6.2
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var (product, _) = await PublishedAsync(admin, category);
        async Task<int> TotalAsync() => (await anon.GetJsonAsync($"/api/catalog/products?categoryId={category}")).GetProperty("total").GetInt32();

        await Poll.UntilAsync(TotalAsync, n => n == 1, "the published product in search");
        var archived = await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/archive", new { version = product.GetProperty("version") });
        await Poll.UntilAsync(TotalAsync, n => n == 0, "the archived product to leave search");
        await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/reactivate", new { version = archived.GetProperty("version") });
        await Poll.UntilAsync(TotalAsync, n => n == 1, "the reactivated product back in search");
    }

    [Fact]
    public async Task ProductPageByIdAndSlugShowsTheStorefrontFields() // CAT-R15, LLD 08 §5.1 GetProduct, §4 (no Markdown source, no inactive SKUs)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var category = Id(await NewCategoryAsync(admin));
        var product = await admin.Http.PostJsonAsync($"{Admin}/products", new
        {
            categoryId = category,
            kind = "physical",
            name = "E2E Page",
            slug = "e2e-" + Users.UniqueSuffix(),
            descriptionMd = "# Title",
            specs = new[] { new { group = "Body", items = new[] { new { label = "Color", value = "Black" } } } },
        });
        var sku = await CreateSkuAsync(admin, product, 12_345);
        product = await PublishAsync(admin, product);
        var slug = product.GetProperty("slug").GetString()!;

        var bySlug = await Poll.UntilAsync(async () => await PublicAsync(anon, slug), v => Items(v, "skus").Length == 1, "the product page");
        var byId = await anon.GetJsonAsync($"/api/catalog/products/{Id(product)}");
        Assert.Equal(bySlug.GetRawText(), byId.GetRawText());
        Assert.Equal(category.ToString(), bySlug.GetProperty("categoryId").GetString());
        Assert.Equal("E2E Page", bySlug.GetProperty("name").GetString());
        Assert.Contains("<h1>Title</h1>", bySlug.GetProperty("descriptionHtml").GetString());
        Assert.False(bySlug.TryGetProperty("descriptionMd", out _)); // staff only
        Assert.False(bySlug.TryGetProperty("serialized", out _));
        Assert.Equal("Black", Items(Items(bySlug, "specs")[0], "items")[0].GetProperty("value").GetString());
        var shownSku = Items(bySlug, "skus")[0];
        Assert.Equal(Id(sku).ToString(), shownSku.GetProperty("id").GetString());
        Assert.Equal(sku.GetProperty("code").GetString(), shownSku.GetProperty("code").GetString());
        Assert.Equal(12_345, Long(shownSku.GetProperty("priceCents")));
        Assert.Equal(12_345, Long(bySlug.GetProperty("minPriceCents")));
        Assert.True(bySlug.TryGetProperty("publishedAt", out _));
        Assert.Equal(0, bySlug.GetProperty("ratingCount").GetInt32());

        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products/not-a-guid")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products/by-slug/e2e-no-such-product")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task PublicProductReviewsListIsEmptyForANewProductAndRefusesUnknownOnes() // REV-R05, LLD 08 §5.1 ListReviews, §6.5
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var anon = Users.Anonymous();
        var (product, _) = await PublishedAsync(admin, Id(await NewCategoryAsync(admin)));
        var customer = await Users.GoogleCustomerAsync();

        foreach (var http in new[] { anon, customer.Http }) // a signed-in customer without a review gets no my_review
        {
            var body = await http.GetJsonAsync($"/api/catalog/products/{Id(product)}/reviews");
            Assert.Empty(Items(body, "reviews"));
            Assert.Equal(0, body.TryGetProperty("total", out var total) ? total.GetInt32() : 0);
            Assert.False(body.TryGetProperty("myReview", out _));
        }
        Assert.Empty(Items(await anon.GetJsonAsync($"/api/catalog/products/{Id(product)}/reviews?page=3"), "reviews"));

        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Guid.NewGuid()}/reviews")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anon.SendAsync(HttpMethod.Get, "/api/catalog/products/not-a-guid/reviews")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Id(product)}/reviews?page=-1")).ExpectValidationAsync("page");
        var draft = await CreateProductAsync(admin, Id(await NewCategoryAsync(admin)));
        await (await anon.SendAsync(HttpMethod.Get, $"/api/catalog/products/{Id(draft)}/reviews")).ExpectErrorAsync(404, "NOT_FOUND"); // a non-visible product
    }

    // ---- customer reviews: only what a black-box customer without a delivered purchase can reach (REV-R01, C-08) ----

    [Fact]
    public async Task ReviewWithoutADeliveredPurchaseIsRefused() // REV-R01, C-08, LLD 08 §5.3 NOT_VERIFIED_BUYER
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (product, _) = await PublishedAsync(admin, Id(await NewCategoryAsync(admin)));
        var customer = await Users.GoogleCustomerAsync();

        await (await customer.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{Id(product)}", new { rating = 5, text = "great" })).ExpectErrorAsync(403, "NOT_VERIFIED_BUYER");
        // Nothing was written: the product has no rating and the customer has no review.
        Assert.Equal(0, (await GetAdminAsync(admin, Id(product))).GetProperty("ratingCount").GetInt32());
        var mine = await customer.Http.GetJsonAsync($"/api/catalog/products/{Id(product)}/reviews");
        Assert.False(mine.TryGetProperty("myReview", out _));
    }

    [Fact]
    public async Task ReviewErrorsBeforeAnyReviewExists() // REV-R04, LLD 08 §5.1 UpsertMyReview, DeleteMyReview, §5.3 VALIDATION_FAILED, NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var category = Id(await NewCategoryAsync(admin));
        var (product, _) = await PublishedAsync(admin, category);
        var draft = await CreateProductAsync(admin, category);
        var plan = await CreateProductAsync(admin, category, kind: "warranty_plan", coverageMonths: 12);
        var customer = await Users.GoogleCustomerAsync();
        var path = $"/api/reviews/{Id(product)}";

        // REV-R04: rating 1 to 5, text at most 2,000 characters. Validation comes before the purchase check.
        await (await customer.Http.SendAsync(HttpMethod.Put, path, new { rating = 0 })).ExpectValidationAsync("rating");
        await (await customer.Http.SendAsync(HttpMethod.Put, path, new { rating = 6 })).ExpectValidationAsync("rating");
        await (await customer.Http.SendAsync(HttpMethod.Put, path, new { rating = 3, text = new string('t', 2_001) })).ExpectValidationAsync("text");

        // NOT_FOUND: an unknown, a draft and a warranty-plan product (§6.5), a malformed id; editing or deleting a review the caller doesn't have.
        await (await customer.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{Guid.NewGuid()}", new { rating = 4 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Put, "/api/reviews/not-a-guid", new { rating = 4 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{Id(draft)}", new { rating = 4 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Put, $"/api/reviews/{Id(plan)}", new { rating = 4 })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Put, path, new { rating = 4, version = 1 })).ExpectErrorAsync(404, "NOT_FOUND"); // an edit with no review
        await (await customer.Http.SendAsync(HttpMethod.Delete, path)).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Delete, $"/api/reviews/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/reviews/not-a-guid")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    // ---- review moderation (REV-R06) ----

    [Fact]
    public async Task ModerationRoutesListAndRefuseUnknownReviews() // REV-R06, LLD 08 §5.1 AdminListReviews, HideReview, UnhideReview; the real hide and unhide are in the review flow tests
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (product, _) = await PublishedAsync(admin, Id(await NewCategoryAsync(admin)));

        var listed = await admin.Http.GetJsonAsync($"{Admin}/reviews?productId={Id(product)}");
        Assert.Empty(Items(listed));
        Assert.Equal(0, listed.TryGetProperty("total", out var total) ? total.GetInt32() : 0);
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Admin}/reviews?productId={Id(product)}&status=hidden")));
        await admin.Http.GetJsonAsync($"{Admin}/reviews?status=visible&pageSize=1&page=1"); // a valid filter and page

        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/reviews?status=bogus")).ExpectValidationAsync("status");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/reviews?productId=nope")).ExpectValidationAsync("product_id");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/reviews?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/reviews?page=-1")).ExpectValidationAsync("page");

        foreach (var action in new[] { "hide", "unhide" })
        {
            await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{Guid.NewGuid()}/{action}", new { reason = "abusive" })).ExpectErrorAsync(404, "NOT_FOUND");
            await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/not-a-guid/{action}", new { reason = "abusive" })).ExpectErrorAsync(404, "NOT_FOUND");
            await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{Guid.NewGuid()}/{action}", new { reason = "" })).ExpectValidationAsync("reason");
            await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/reviews/{Guid.NewGuid()}/{action}", new { reason = new string('r', 501) })).ExpectValidationAsync("reason");
        }
    }

    // ---- helpers ----

    private static string Fill(string path) => path.Replace("{id}", Guid.NewGuid().ToString());

    private static object? BodyFor(string method) => method is "POST" or "PUT" ? new { } : null;

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    /// <summary>int64 fields are JSON strings in the transcoded API (proto3 JSON).</summary>
    private static long Long(JsonElement e) => e.ValueKind == JsonValueKind.String ? long.Parse(e.GetString()!) : e.GetInt64();

    /// <summary>An array property, empty when the transcoder left it out (proto3 JSON may omit empty repeated fields).</summary>
    private static JsonElement[] Items(JsonElement json, string name = "items") => json.TryGetProperty(name, out var array) ? array.EnumerateArray().ToArray() : [];

    private static string Code() => "E2E-" + Users.UniqueSuffix().ToUpperInvariant();

    /// <summary>A letters-only token that is one search term, unique per call.</summary>
    private static string Word() => "zq" + string.Concat(Guid.NewGuid().ToByteArray().Take(8).Select(b => (char)('a' + b % 26)));

    private static async Task<JsonElement> NewCategoryAsync(Staff admin, Guid? parent = null)
    {
        var suffix = Users.UniqueSuffix();
        return await admin.Http.PostJsonAsync($"{Admin}/categories", new { parentId = parent?.ToString() ?? "", name = "E2E " + suffix, slug = "e2e-cat-" + suffix, sortOrder = 0 });
    }

    private static object CategoryBody(JsonElement category, string? name = null, string? slug = null, string? parentId = null) => new
    {
        parentId = parentId ?? category.GetProperty("parentId").GetString() ?? "",
        name = name ?? category.GetProperty("name").GetString(),
        slug = slug ?? category.GetProperty("slug").GetString(),
        sortOrder = 0,
        version = category.GetProperty("version"),
    };

    private static object NewProduct(
        Guid categoryId, string kind = "physical", string? name = null, string? slug = null, string descriptionMd = "E2E catalog product.",
        int coverageMonths = 0, bool serialized = false)
    {
        var suffix = Users.UniqueSuffix();
        return new { categoryId, kind, name = name ?? "e2e-" + suffix, slug = slug ?? "e2e-" + suffix, descriptionMd, coverageMonths, serialized };
    }

    private static Task<JsonElement> CreateProductAsync(Staff admin, Guid categoryId, string kind = "physical", string? name = null, int coverageMonths = 0) =>
        admin.Http.PostJsonAsync($"{Admin}/products", NewProduct(categoryId, kind, name, coverageMonths: coverageMonths));

    /// <summary>The update body that repeats the product as read, with the given fields changed (UpdateProduct replaces every field).</summary>
    private static object ProductBody(
        JsonElement p, string? name = null, string? slug = null, string? description = null, string? descriptionMd = null, Guid? categoryId = null, bool? serialized = null) => new
        {
            categoryId = categoryId?.ToString() ?? p.GetProperty("categoryId").GetString(),
            name = name ?? p.GetProperty("name").GetString(),
            slug = slug ?? p.GetProperty("slug").GetString(),
            descriptionMd = descriptionMd ?? description ?? p.GetProperty("descriptionMd").GetString(),
            specs = p.TryGetProperty("specs", out var specs) ? specs : JsonDocument.Parse("[]").RootElement,
            serialized = serialized ?? (p.TryGetProperty("serialized", out var s) && s.GetBoolean()),
            coverageMonths = p.TryGetProperty("coverageMonths", out var months) ? months.GetInt32() : 0,
            version = p.GetProperty("version"),
        };

    private static Task<JsonElement> GetAdminAsync(Staff admin, Guid id) => admin.Http.GetJsonAsync($"{Admin}/products/{id}");

    private static async Task<JsonElement> CreateSkuAsync(Staff admin, JsonElement product, long priceCents = 19_900, string[]? optionValueIds = null, string? code = null) =>
        await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/skus", new { code = code ?? Code(), priceCents, optionValueIds = optionValueIds ?? [] });

    /// <summary>Publishes a draft that already has a SKU, with the current version.</summary>
    private static async Task<JsonElement> PublishAsync(Staff admin, JsonElement product) =>
        await admin.Http.PostJsonAsync($"{Admin}/products/{Id(product)}/publish", new { version = (await GetAdminAsync(admin, Id(product))).GetProperty("version") });

    /// <summary>A physical product with one SKU priced <paramref name="priceCents"/>, published; returns the active product and the SKU.</summary>
    private static async Task<(JsonElement Product, JsonElement Sku)> PublishedAsync(Staff admin, Guid categoryId, long priceCents = 19_900)
    {
        var product = await CreateProductAsync(admin, categoryId);
        var sku = await CreateSkuAsync(admin, product, priceCents);
        return (await PublishAsync(admin, product), sku);
    }

    /// <summary>A published product with Storage {256, 512} and Color {Black, White}, and the SKUs (256, Black) at <paramref name="priceA"/> and (512, White) at <paramref name="priceB"/>.</summary>
    private static async Task<(JsonElement Product, JsonElement SkuA, JsonElement SkuB)> TwoSkuProductAsync(Staff admin, Guid categoryId, long priceA, long priceB)
    {
        var options = await SetOptionsAsync(admin, await CreateProductAsync(admin, categoryId));
        var ids = Items(options, "options").Select(t => Items(t, "values").Select(v => v.GetProperty("id").GetString()!).ToArray()).ToArray(); // [storage[], color[]]
        var a = await CreateSkuAsync(admin, options, priceA, [ids[0][0], ids[1][0]]);
        var b = await CreateSkuAsync(admin, options, priceB, [ids[0][1], ids[1][1]]);
        return (await PublishAsync(admin, options), a, b);
    }

    /// <summary>Storage {256, 512} and Color {Black, White}, in that order; returns the product with its option ids.</summary>
    private static Task<JsonElement> SetOptionsAsync(Staff admin, JsonElement product) =>
        admin.Http.PutJsonAsync($"{Admin}/products/{Id(product)}/options", new
        {
            optionTypes = new object[]
            {
                new { name = "Storage", values = new[] { new { value = "256" }, new { value = "512" } } },
                new { name = "Color", values = new[] { new { value = "Black" }, new { value = "White" } } },
            },
            version = product.GetProperty("version"),
        });

    private static async Task<JsonElement> PublicAsync(Client http, string slug) => await http.GetJsonAsync($"/api/catalog/products/by-slug/{slug}");

    private static Task VisibleAsync(Client http, string slug, bool visible) => Poll.UntilAsync(
        async () =>
        {
            using var response = await http.SendAsync(HttpMethod.Get, $"/api/catalog/products/by-slug/{slug}");
            return response.StatusCode == HttpStatusCode.OK;
        },
        shown => shown == visible,
        visible ? "the product to be visible" : "the product to disappear");

    /// <summary>
    /// PUTs bytes to the presigned URL. The catalog signs for host <c>minio:9000</c>, which the host cannot resolve, so the request goes to the
    /// published loopback port with the signed <c>Host</c> header, and SigV4 still matches.
    /// </summary>
    private static async Task<HttpResponseMessage> PutBytesAsync(JsonElement upload, string contentType, byte[] bytes)
    {
        var signed = new Uri(upload.GetProperty("uploadUrl").GetString()!);
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(Origin + signed.PathAndQuery));
        request.Headers.Host = signed.Authority;
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await Storage.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
