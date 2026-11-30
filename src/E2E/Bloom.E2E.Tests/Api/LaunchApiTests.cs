using System.Net;
using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Launch routes through the gateway (LLD 01 §5, §6, §11; LLD 07 §5.1; product rules LCH). Every test makes its own launches, products and customers with a unique suffix,
/// so the suite can run twice on one stack. Admin calls use the shared admin (role <c>admin</c>); other roles are invited where a test is about roles.
/// A launch that must be open uses Shop.LaunchAsync with a few seconds of delay and polls the stage (the scheduler runs every 5 s); a launch that must be released
/// has its release date moved to just after its launch time in the launch database (the only database write), because waiting a day is not possible.
/// Waiting-room status is polled with a customer client that waits out 429 (<c>wr-status</c> allows one call every 2 s after a burst of 5); the two 429 tests use fresh customers.
///
/// Not reachable black-box, so not tested here:
/// - <c>HoldAllocation</c> (internal gRPC, called by order at checkout) and its reasons <c>PASS_INVALID</c>, <c>PASS_EXPIRED</c>, <c>PASS_ALREADY_USED</c>, <c>LAUNCH_NOT_OPEN</c>,
///   <c>SKU_NOT_IN_LAUNCH</c>, <c>LIMIT_EXCEEDED</c>, <c>SOLD_OUT</c>, <c>HOLD_CONFLICT</c>; settlement (<c>order.paid.v1</c>, release command, L-01 to L-04, L-09 to L-11); the
///   <c>sold_out</c> waiting-room state, the room closing when sold out (L-12) and admission resuming after a release (LCH-R17, R18, R23): the launch flow tests (checkout with a pass).
/// - Admission order (L-05, L-06 statistical or timing-bound), the admission rate per tick (L-07), the stuck-hold monitor and the metrics of LLD 01 §10.
/// - <c>UNAVAILABLE</c> when catalog or Redis is down (§5.2, §8), and the audit and stage-changed messages (<c>identity.staff-action-recorded.v1</c>, <c>launch.stage-changed.v1</c>; the
///   catalog side of the stage event is in the catalog flow tests).
/// - <c>ALLOCATION_DECREASE_NOT_ALLOWED</c> for lowering below held or sold units: it needs a hold.
/// - Validation of the customer routes: their only input is the launch id, and an unknown id is <c>NOT_FOUND</c> (LLD 01 §5.4), which is tested; a malformed id is the same, doc-silent: code-only (owner item).
/// </summary>
public sealed class LaunchApiTests
{
    private const string Admin = "/api/admin/launches";

    // ---- (b) no token and (c) wrong kind of caller, per route ----

    /// <summary>Every admin route (LLD 07 §5.1: catalog manager and admin).</summary>
    private static readonly (string Method, string Path)[] AdminRoutes =
    [
        ("GET", ""),
        ("POST", ""),
        ("GET", "/{id}"),
        ("POST", "/{id}/products"),
        ("POST", "/{id}/skus"),
        ("PUT", "/{id}/skus/{id}/allocation"),
        ("PUT", "/{id}/products/{id}/purchase-limit"),
        ("PUT", "/{id}/release-date"),
        ("PUT", "/{id}/launch-time"),
        ("PUT", "/{id}/admission-rate"),
        ("POST", "/{id}/publish"),
    ];

    private static readonly (string Method, string Path)[] WaitingRoomRoutes = [("POST", "/api/launches/{id}/waiting-room"), ("GET", "/api/launches/{id}/waiting-room")];

    public static IEnumerable<object[]> AdminRouteRows => AdminRoutes.Select(r => new object[] { r.Method, Admin + r.Path });

    public static IEnumerable<object[]> IdRouteRows => AdminRoutes.Where(r => r.Path.Contains("{id}")).Select(r => new object[] { r.Method, r.Path });

    public static IEnumerable<object[]> WaitingRoomRouteRows => WaitingRoomRoutes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(AdminRouteRows))]
    [MemberData(nameof(WaitingRoomRouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3: only GET /api/launches/{id} is public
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
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("warehouse")]
    [InlineData("support")]
    public async Task WarehouseAndSupportCannotUseAdminRoutes(string role) // LLD 07 §5.1: launches are for catalog manager and admin
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        foreach (var (method, path) in AdminRoutes)
        {
            using var response = await staff.Http.SendAsync(new HttpMethod(method), Fill(Admin + path), BodyFor(method));
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    [Theory]
    [MemberData(nameof(WaitingRoomRouteRows))]
    public async Task StaffCannotUseTheWaitingRoom(string method, string path) // LLD 07 §5.1, LLD 01 §5.1: Customer only
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Fact]
    public async Task CatalogManagerRunsALaunch() // LLD 07 §5.1, LLD 01 §5.1: catalog manager may call every admin method
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var manager = await Users.StaffAsync("catalog_manager");
        var launch = await CreateAsync(manager);
        var id = Guid.Parse(Id(launch));
        var (productId, skuId) = await Shop.ProductAsync(admin, stock: 0, publish: false);

        Assert.Equal(id.ToString(), Id(await manager.Http.GetJsonAsync($"{Admin}/{id}")));
        await manager.Http.PostJsonAsync($"{Admin}/{id}/products", new { productId, purchaseLimit = 1 });
        await manager.Http.PostJsonAsync($"{Admin}/{id}/skus", new { skuId, productId, allocation = 3 });
        var published = await PublishAsync(manager, id);
        Assert.Equal("announced", Text(published, "stage"));
        Assert.Contains(Items(await manager.Http.GetJsonAsync(Admin + "?pageSize=100"), "launches"), l => Id(l) == id.ToString());
    }

    // ---- GetLaunch (public) ----

    [Fact]
    public async Task GetLaunchIsPublicAndShowsOnlyTheStorefrontFields() // LLD 01 §5.1 GetLaunch, LLD 07 §5.1: public, no counts and no version
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        var anonymous = Users.Anonymous();

        // A draft is never visible (LLD 01 §5.1 GetLaunch, §5.4 NOT_FOUND).
        await (await anonymous.SendAsync(HttpMethod.Get, $"/api/launches/{draft.Id}")).ExpectErrorAsync(404, "NOT_FOUND");

        await PublishAsync(admin, draft.Id);
        var view = await anonymous.GetJsonAsync($"/api/launches/{draft.Id}");
        Assert.Equal(draft.Id.ToString(), Id(view));
        Assert.StartsWith("e2e-launch-", Text(view, "name"));
        Assert.Equal("announced", Text(view, "stage"));
        Assert.Equal("not_open", Text(view, "waitingRoomState")); // two hours before launch time: the room opens 15 minutes before (LCH-R05)
        Assert.True(Time(view, "releaseDate") > Time(view, "launchTime"));
        var product = Assert.Single(Items(view, "products"));
        Assert.Equal(draft.ProductId.ToString(), Text(product, "productId"));
        Assert.Equal(2, Cents(product, "purchaseLimit"));
        var sku = Assert.Single(Items(view, "skus"));
        Assert.Equal(draft.SkuId.ToString(), Text(sku, "skuId"));
        Assert.Equal(draft.ProductId.ToString(), Text(sku, "productId"));
        Assert.False(view.TryGetProperty("version", out _), "the public view has no version");
        Assert.False(view.TryGetProperty("admissionRate", out _), "the public view has no admission rate");
        Assert.False(sku.TryGetProperty("allocation", out _), "the public view has no counts");
    }

    [Fact]
    public async Task GetLaunchOfAnUnknownOrMalformedIdIs404() // LLD 01 §5.1 GetLaunch, §5.4 NOT_FOUND; a malformed id is doc-silent: code-only (owner item)
    {
        Stack.Require();
        var anonymous = Users.Anonymous();
        await (await anonymous.SendAsync(HttpMethod.Get, $"/api/launches/{Guid.NewGuid()}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await anonymous.SendAsync(HttpMethod.Get, "/api/launches/not-a-guid")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    // ---- create, get, list (LLD 01 §5.1, §6.7) ----

    [Fact]
    public async Task CreateGetAndListLaunch() // LLD 01 §5.1 CreateLaunch, AdminGetLaunch, AdminListLaunches
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var launchTime = DateTime.UtcNow.AddHours(3);
        var created = await admin.Http.PostJsonAsync(Admin, new { name = "  e2e-launch-" + Users.UniqueSuffix() + "  ", launchTime, releaseDate = launchTime.AddDays(2), admissionRate = 7 });

        var id = Guid.Parse(Id(created));
        Assert.StartsWith("e2e-launch-", Text(created, "name")); // trimmed
        Assert.Equal("draft", Text(created, "stage"));
        Assert.Equal(7, Cents(created, "admissionRate"));
        Assert.True(Math.Abs((Time(created, "launchTime") - launchTime).TotalSeconds) < 1);
        Assert.True(Math.Abs((Time(created, "releaseDate") - launchTime.AddDays(2)).TotalSeconds) < 1);
        Assert.False(created.TryGetProperty("waitingRoomClosedAt", out _));
        Assert.NotEqual(default, Time(created, "createdAt"));
        Assert.NotEqual(default, Time(created, "updatedAt"));

        var read = await admin.Http.GetJsonAsync($"{Admin}/{id}");
        Assert.Equal(Cents(created, "version"), Cents(read, "version"));
        Assert.Empty(Items(read, "products"));
        Assert.Empty(Items(read, "skus"));

        // A draft with a product and a SKU: the get shows the limit and the counters, the list leaves both out.
        var draft = await DraftAsync(admin);
        var full = await admin.Http.GetJsonAsync($"{Admin}/{draft.Id}");
        Assert.Equal(2, Cents(Assert.Single(Items(full, "products")), "purchaseLimit"));
        var sku = Assert.Single(Items(full, "skus"));
        Assert.Equal(5, Cents(sku, "allocation"));
        Assert.Equal(0, Cents(sku, "held"));
        Assert.Equal(0, Cents(sku, "sold"));
        var listed = Items(await admin.Http.GetJsonAsync(Admin + "?pageSize=100"), "launches").Single(l => Id(l) == draft.Id.ToString());
        Assert.Empty(Items(listed, "products"));
        Assert.Empty(Items(listed, "skus"));
    }

    [Fact]
    public async Task ListLaunchesPagesNewestFirst() // LLD 01 §5.1 AdminListLaunches (page of ids and a page token)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await CreateAsync(admin);
        await CreateAsync(admin);

        var first = await admin.Http.GetJsonAsync(Admin + "?pageSize=1");
        var token = Text(first, "nextPageToken");
        Assert.NotEmpty(token);
        var second = await admin.Http.GetJsonAsync($"{Admin}?pageSize=1&pageToken={Uri.EscapeDataString(token)}");
        var (newer, older) = (Assert.Single(Items(first, "launches")), Assert.Single(Items(second, "launches")));
        Assert.NotEqual(Id(newer), Id(older));
        Assert.True(Time(newer, "createdAt") >= Time(older, "createdAt"), "newest first");

        var all = Items(await admin.Http.GetJsonAsync(Admin), "launches"); // page_size 0 means 20
        Assert.InRange(all.Length, 2, 20);
    }

    [Fact]
    public async Task ListLaunchesRefusesABadPage() // LLD 01 §5.4 VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await (await admin.Http.SendAsync(HttpMethod.Get, Admin + "?pageSize=101")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, Admin + "?pageSize=-1")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, Admin + "?pageToken=not-a-token")).ExpectValidationAsync("page_token");
    }

    [Fact]
    public async Task CreateLaunchRefusesBadInput() // LLD 01 §5.4 VALIDATION_FAILED, §6.7 Create, L-22
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var launchTime = DateTime.UtcNow.AddHours(3);
        var releaseDate = launchTime.AddDays(1);
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "  ", launchTime, releaseDate, admissionRate = 5 })).ExpectValidationAsync("name");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", releaseDate, admissionRate = 5 })).ExpectValidationAsync("launch_time");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", launchTime, admissionRate = 5 })).ExpectValidationAsync("release_date");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", launchTime, releaseDate = launchTime, admissionRate = 5 })).ExpectValidationAsync("release_date");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", launchTime, releaseDate = launchTime.AddSeconds(-1), admissionRate = 5 })).ExpectValidationAsync("release_date");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", launchTime, releaseDate, admissionRate = 0 })).ExpectValidationAsync("admission_rate");
        await (await admin.Http.SendAsync(HttpMethod.Post, Admin, new { name = "e2e", launchTime, releaseDate, admissionRate = 201 })).ExpectValidationAsync("admission_rate"); // ceiling 200

        // The ceiling itself is allowed.
        var atCeiling = await admin.Http.PostJsonAsync(Admin, new { name = "e2e-launch-" + Users.UniqueSuffix(), launchTime, releaseDate, admissionRate = 200 });
        Assert.Equal(200, Cents(atCeiling, "admissionRate"));
    }

    // ---- draft edits (LLD 01 §6.7) ----

    [Fact]
    public async Task DraftEditsBumpTheVersionAndPublishAnnounces() // LLD 01 §5.1, §6.7 (every write adds 1 to version), LCH-R02, LCH-R24, LCH-R25, LCH-R27
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        var version = await VersionAsync(admin, draft.Id);

        var edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 0, version = v })); // a draft may go to 0
        Assert.Equal(version + 1, Cents(edited, "version"));
        Assert.Equal(0, Cents(Assert.Single(Items(edited, "skus")), "allocation"));
        edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 8, version = v }));
        Assert.Equal(version + 2, Cents(edited, "version"));
        Assert.Equal(8, Cents(Assert.Single(Items(edited, "skus")), "allocation"));

        edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/products/{draft.ProductId}/purchase-limit", v => new { purchaseLimit = 3, version = v }));
        Assert.Equal(version + 3, Cents(edited, "version"));
        Assert.Equal(3, Cents(Assert.Single(Items(edited, "products")), "purchaseLimit"));

        var releaseDate = DateTime.UtcNow.AddDays(3);
        edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, "/release-date", v => new { releaseDate, version = v }));
        Assert.Equal(version + 4, Cents(edited, "version"));
        Assert.True(Math.Abs((Time(edited, "releaseDate") - releaseDate).TotalSeconds) < 1);

        var launchTime = DateTime.UtcNow.AddHours(5);
        edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, "/launch-time", v => new { launchTime, version = v }));
        Assert.Equal(version + 5, Cents(edited, "version"));
        Assert.True(Math.Abs((Time(edited, "launchTime") - launchTime).TotalSeconds) < 1);

        edited = await Client.JsonAsync(await PutAsync(admin, draft.Id, "/admission-rate", v => new { admissionRate = 9, version = v }));
        Assert.Equal(version + 6, Cents(edited, "version"));
        Assert.Equal(9, Cents(edited, "admissionRate"));

        var published = await PublishAsync(admin, draft.Id);
        Assert.Equal(version + 7, Cents(published, "version"));
        Assert.Equal("announced", Text(published, "stage"));
        Assert.Equal("announced", Text(await admin.Http.GetJsonAsync($"{Admin}/{draft.Id}"), "stage"));
    }

    [Fact]
    public async Task AddProductAndSkuRefuseBadInput() // LLD 01 §5.4 VALIDATION_FAILED, §6.7 Add product, Add SKU
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var launch = Guid.Parse(Id(await CreateAsync(admin)));
        var (productId, skuId) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        var (otherProductId, otherSkuId) = await Shop.ProductAsync(admin, stock: 0, publish: false);

        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{launch}/products", new { productId = "nope", purchaseLimit = 1 })).ExpectValidationAsync("product_id");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{launch}/products", new { productId, purchaseLimit = 0 })).ExpectValidationAsync("purchase_limit");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{launch}/products", new { productId, purchaseLimit = -1 })).ExpectValidationAsync("purchase_limit");
        await admin.Http.PostJsonAsync($"{Admin}/{launch}/products", new { productId, purchaseLimit = 1 });
        // A product is in one launch only: again in this one, and in another one.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{launch}/products", new { productId, purchaseLimit = 1 })).ExpectValidationAsync("product_id");
        var other = Guid.Parse(Id(await CreateAsync(admin)));
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{other}/products", new { productId, purchaseLimit = 1 })).ExpectValidationAsync("product_id");

        var sku = $"{Admin}/{launch}/skus";
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId = "nope", productId, allocation = 1 })).ExpectValidationAsync("sku_id");
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId, productId = "nope", allocation = 1 })).ExpectValidationAsync("product_id");
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId, productId, allocation = -1 })).ExpectValidationAsync("allocation");
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId, productId = otherProductId, allocation = 1 })).ExpectValidationAsync("sku_id"); // that product is not in this launch
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId = Guid.NewGuid(), productId, allocation = 1 })).ExpectValidationAsync("sku_id"); // catalog does not know it
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId = otherSkuId, productId, allocation = 1 })).ExpectValidationAsync("sku_id"); // it belongs to another product
        await admin.Http.PostJsonAsync(sku, new { skuId, productId, allocation = 1 });
        await (await admin.Http.SendAsync(HttpMethod.Post, sku, new { skuId, productId, allocation = 1 })).ExpectValidationAsync("sku_id"); // a SKU is in one launch only
    }

    [Fact]
    public async Task EditsRefuseBadInputAndUnknownChildren() // LLD 01 §5.4 VALIDATION_FAILED, NOT_FOUND, §6.7 SetAllocation to SetAdmissionRate, L-22
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        var sku = $"/skus/{draft.SkuId}/allocation";
        var product = $"/products/{draft.ProductId}/purchase-limit";

        await (await PutAsync(admin, draft.Id, sku, v => new { allocation = -1, version = v })).ExpectValidationAsync("allocation");
        await (await PutAsync(admin, draft.Id, "/skus/nope/allocation", v => new { allocation = 1, version = v })).ExpectValidationAsync("sku_id");
        await (await PutAsync(admin, draft.Id, $"/skus/{Guid.NewGuid()}/allocation", v => new { allocation = 1, version = v })).ExpectErrorAsync(404, "NOT_FOUND");

        await (await PutAsync(admin, draft.Id, product, v => new { purchaseLimit = 0, version = v })).ExpectValidationAsync("purchase_limit");
        await (await PutAsync(admin, draft.Id, "/products/nope/purchase-limit", v => new { purchaseLimit = 1, version = v })).ExpectValidationAsync("product_id");
        await (await PutAsync(admin, draft.Id, $"/products/{Guid.NewGuid()}/purchase-limit", v => new { purchaseLimit = 1, version = v })).ExpectErrorAsync(404, "NOT_FOUND");

        await (await PutAsync(admin, draft.Id, "/release-date", v => new { version = v })).ExpectValidationAsync("release_date");
        await (await PutAsync(admin, draft.Id, "/release-date", v => new { releaseDate = DateTime.UtcNow.AddMinutes(-1), version = v })).ExpectValidationAsync("release_date"); // LCH-R27: in the future
        await (await PutAsync(admin, draft.Id, "/release-date", v => new { releaseDate = DateTime.UtcNow.AddMinutes(10), version = v })).ExpectValidationAsync("release_date"); // and after launch time (2 h)

        await (await PutAsync(admin, draft.Id, "/launch-time", v => new { version = v })).ExpectValidationAsync("launch_time");
        await (await PutAsync(admin, draft.Id, "/launch-time", v => new { launchTime = DateTime.UtcNow.AddDays(2), version = v })).ExpectValidationAsync("launch_time"); // after release date (+1 day)

        await (await PutAsync(admin, draft.Id, "/admission-rate", v => new { admissionRate = 0, version = v })).ExpectValidationAsync("admission_rate");
        await (await PutAsync(admin, draft.Id, "/admission-rate", v => new { admissionRate = 201, version = v })).ExpectValidationAsync("admission_rate"); // L-22

        // A malformed launch id is a validation failure on admin methods (LLD 01 §5.4 VALIDATION_FAILED names the field; that a malformed id is one is doc-silent: code-only, owner item).
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Admin}/not-a-guid")).ExpectValidationAsync("launch_id");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/not-a-guid/admission-rate", new { admissionRate = 1, version = 1 })).ExpectValidationAsync("launch_id");
    }

    [Fact]
    public async Task PublishNeedsASkuForEveryProductAndAFutureLaunchTime() // LLD 01 §6.7 PublishLaunch (VALIDATION_FAILED on skus or launch_time)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();

        var empty = Guid.Parse(Id(await CreateAsync(admin)));
        await (await PutAsync(admin, empty, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectValidationAsync("skus");

        var bare = await DraftAsync(admin);
        var (extraProduct, _) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        await admin.Http.PostJsonAsync($"{Admin}/{bare.Id}/products", new { productId = extraProduct, purchaseLimit = 1 });
        await (await PutAsync(admin, bare.Id, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectValidationAsync("skus"); // that product has no SKU

        var late = await DraftAsync(admin);
        await Db.BackdateAsync("bloom_launch", "UPDATE launches SET launch_time = now() - interval '1 hour' WHERE id = $1", late.Id);
        await (await PutAsync(admin, late.Id, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectValidationAsync("launch_time");
        Assert.Equal("draft", Text(await admin.Http.GetJsonAsync($"{Admin}/{late.Id}"), "stage"));
    }

    // ---- errors every route gives (LLD 01 §5.4) ----

    [Theory]
    [MemberData(nameof(IdRouteRows))]
    public async Task AnUnknownLaunchIs404(string method, string path) // LLD 01 §5.4 NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), Admin + Fill(path), method == "GET" ? null : ValidBody(path));
        await response.ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task AStaleVersionIs409AndIsCheckedBeforeTheStage() // LLD 01 §5.4 CONCURRENCY_CONFLICT, §6.7 (the version is checked before the stage rules), 00-reliability §9
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        var stale = await VersionAsync(admin, draft.Id) - 1;

        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/skus/{draft.SkuId}/allocation", new { allocation = 6, version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/products/{draft.ProductId}/purchase-limit", new { purchaseLimit = 1, version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/release-date", new { releaseDate = DateTime.UtcNow.AddDays(4), version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/launch-time", new { launchTime = DateTime.UtcNow.AddHours(4), version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/admission-rate", new { admissionRate = 3, version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{draft.Id}/publish", new { version = stale })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        Assert.Equal("draft", Text(await admin.Http.GetJsonAsync($"{Admin}/{draft.Id}"), "stage"));

        // On an announced launch, SetLaunchTime with the old version is a conflict; with the current one it is INVALID_STAGE.
        await PublishAsync(admin, draft.Id);
        var current = await VersionAsync(admin, draft.Id);
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/launch-time", new { launchTime = DateTime.UtcNow.AddHours(4), version = current - 1 })).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await admin.Http.SendAsync(HttpMethod.Put, $"{Admin}/{draft.Id}/launch-time", new { launchTime = DateTime.UtcNow.AddHours(4), version = current })).ExpectErrorAsync(400, "INVALID_STAGE");
    }

    // ---- stages (LLD 01 §6.1, §6.7) ----

    [Fact]
    public async Task AnAnnouncedLaunchTakesMoreSkusAndIncreasesButNotADecrease() // LLD 01 §6.7, L-13, L-19, L-20, LCH-R24, LCH-R25, LCH-R27
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        await PublishAsync(admin, draft.Id);

        // L-19: a product and a SKU can still be added; the public view shows the new SKU.
        var (productId, skuId) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        await admin.Http.PostJsonAsync($"{Admin}/{draft.Id}/products", new { productId, purchaseLimit = 1 });
        var added = await admin.Http.PostJsonAsync($"{Admin}/{draft.Id}/skus", new { skuId, productId, allocation = 4 });
        Assert.Equal(2, Items(added, "skus").Length);
        Assert.Equal(2, Items(await Users.Anonymous().GetJsonAsync($"/api/launches/{draft.Id}"), "skus").Length);

        // L-13: no decrease, an equal or higher value is fine.
        await (await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 4, version = v })).ExpectErrorAsync(400, "ALLOCATION_DECREASE_NOT_ALLOWED");
        await (await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 0, version = v })).ExpectErrorAsync(400, "ALLOCATION_DECREASE_NOT_ALLOWED");
        var raised = await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 7, version = v }));
        Assert.Equal(7, Items(raised, "skus").Single(s => Text(s, "skuId") == draft.SkuId.ToString()).GetProperty("allocation").GetInt32());
        await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/skus/{draft.SkuId}/allocation", v => new { allocation = 7, version = v }));

        // The limit and the release date can still change; the launch time is fixed (L-20); it cannot be published twice.
        var limited = await Client.JsonAsync(await PutAsync(admin, draft.Id, $"/products/{draft.ProductId}/purchase-limit", v => new { purchaseLimit = 1, version = v }));
        Assert.Equal(1, Cents(Items(limited, "products").Single(p => Text(p, "productId") == draft.ProductId.ToString()), "purchaseLimit"));
        await Client.JsonAsync(await PutAsync(admin, draft.Id, "/release-date", v => new { releaseDate = DateTime.UtcNow.AddDays(5), version = v }));
        await Client.JsonAsync(await PutAsync(admin, draft.Id, "/admission-rate", v => new { admissionRate = 2, version = v }));
        await (await PutAsync(admin, draft.Id, "/launch-time", v => new { launchTime = DateTime.UtcNow.AddHours(4), version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, draft.Id, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectErrorAsync(400, "INVALID_STAGE");
    }

    [Fact]
    public async Task APreorderOpenLaunchLocksLimitsAndStructure() // LLD 01 §6.7, L-14, L-20, L-21, LCH-R24, LCH-R25
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (id, productId, skuId) = await Shop.LaunchAsync(admin, allocation: 3, purchaseLimit: 2, stock: 3, TimeSpan.FromSeconds(6), admissionRate: 5);
        var (otherProduct, otherSku) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        await WaitForStageAsync(admin, id, "preorder_open");

        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{id}/products", new { productId = otherProduct, purchaseLimit = 1 })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{id}/skus", new { skuId = otherSku, productId = otherProduct, allocation = 1 })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/launch-time", v => new { launchTime = DateTime.UtcNow.AddHours(4), version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, $"/products/{productId}/purchase-limit", v => new { purchaseLimit = 1, version = v })).ExpectErrorAsync(400, "PURCHASE_LIMIT_LOCKED"); // L-14
        await (await PutAsync(admin, id, $"/skus/{skuId}/allocation", v => new { allocation = 2, version = v })).ExpectErrorAsync(400, "ALLOCATION_DECREASE_NOT_ALLOWED");

        var raised = await Client.JsonAsync(await PutAsync(admin, id, $"/skus/{skuId}/allocation", v => new { allocation = 4, version = v }));
        Assert.Equal(4, Cents(Assert.Single(Items(raised, "skus")), "allocation"));
        var slower = await Client.JsonAsync(await PutAsync(admin, id, "/admission-rate", v => new { admissionRate = 1, version = v })); // L-21: allowed mid-launch
        Assert.Equal(1, Cents(slower, "admissionRate"));
        await Client.JsonAsync(await PutAsync(admin, id, "/release-date", v => new { releaseDate = DateTime.UtcNow.AddDays(6), version = v }));

        var view = await Users.Anonymous().GetJsonAsync($"/api/launches/{id}");
        Assert.Equal("preorder_open", Text(view, "stage"));
        Assert.Equal("open", Text(view, "waitingRoomState"));
    }

    [Fact]
    public async Task AReleasedLaunchIsClosedAndFrozen() // LLD 01 §6.1, §6.7, L-15, LCH-R23, LCH-R27, LCH-R28
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (id, productId, skuId) = await ReleasedAsync(admin);
        var (otherProduct, otherSku) = await Shop.ProductAsync(admin, stock: 0, publish: false);

        var view = await Users.Anonymous().GetJsonAsync($"/api/launches/{id}");
        Assert.Equal("released", Text(view, "stage"));
        Assert.Equal("closed", Text(view, "waitingRoomState"));
        Assert.NotEqual(default, Time(await admin.Http.GetJsonAsync($"{Admin}/{id}"), "waitingRoomClosedAt"));

        var customer = await Users.GoogleCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/launches/{id}/waiting-room")).ExpectErrorAsync(400, "WAITING_ROOM_CLOSED");
        var status = await customer.Http.GetJsonAsync($"/api/launches/{id}/waiting-room");
        Assert.Equal("closed", Text(status, "state"));
        Assert.Equal(0, Cents(status, "position")); // unset: only a queued customer has a position

        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{id}/products", new { productId = otherProduct, purchaseLimit = 1 })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Admin}/{id}/skus", new { skuId = otherSku, productId = otherProduct, allocation = 1 })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/launch-time", v => new { launchTime = DateTime.UtcNow.AddHours(4), version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/publish", v => new { version = v }, HttpMethod.Post)).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/admission-rate", v => new { admissionRate = 2, version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, "/release-date", v => new { releaseDate = DateTime.UtcNow.AddDays(9), version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, $"/skus/{skuId}/allocation", v => new { allocation = 9, version = v })).ExpectErrorAsync(400, "INVALID_STAGE");
        await (await PutAsync(admin, id, $"/products/{productId}/purchase-limit", v => new { purchaseLimit = 1, version = v })).ExpectErrorAsync(400, "PURCHASE_LIMIT_LOCKED");
    }

    // ---- waiting room (LLD 01 §6.2, §6.3, §6.4) ----

    [Fact]
    public async Task WaitingRoomIsNotOpenMoreThan15MinutesBeforeLaunch() // LLD 01 §5.4 WAITING_ROOM_NOT_OPEN, §6.3, LCH-R05
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin); // launch time in 2 hours
        var customer = await Users.GoogleCustomerAsync();

        // A draft is not visible at all.
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/launches/{draft.Id}/waiting-room")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/launches/{draft.Id}/waiting-room")).ExpectErrorAsync(404, "NOT_FOUND");

        await PublishAsync(admin, draft.Id);
        await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/launches/{draft.Id}/waiting-room")).ExpectErrorAsync(400, "WAITING_ROOM_NOT_OPEN");
        var status = await customer.Http.GetJsonAsync($"/api/launches/{draft.Id}/waiting-room");
        Assert.Equal("not_open", Text(status, "state"));
        Assert.InRange(Cents(status, "pollAfterSeconds"), 4, 6);
        Assert.Equal(0, Cents(status, "position")); // unset: only a queued customer has a position
        Assert.Equal("", Text(status, "passToken"));
    }

    [Fact]
    public async Task WaitingRoomOfAnUnknownLaunchIs404() // LLD 01 §5.4 NOT_FOUND; a malformed id is doc-silent: code-only (owner item)
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        foreach (var id in new[] { Guid.NewGuid().ToString(), "not-a-guid" })
        {
            await (await customer.Http.SendAsync(HttpMethod.Post, $"/api/launches/{id}/waiting-room")).ExpectErrorAsync(404, "NOT_FOUND");
            await (await customer.Http.SendAsync(HttpMethod.Get, $"/api/launches/{id}/waiting-room")).ExpectErrorAsync(404, "NOT_FOUND");
        }
    }

    [Fact]
    public async Task JoiningTheOpenRoomQueuesOnePositionPerAccount() // LLD 01 §6.2, §6.3, §5.4 NOT_IN_QUEUE, LCH-R05, LCH-R06
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (id, _, _) = await Shop.LaunchAsync(admin, allocation: 5, purchaseLimit: 1, stock: 5, TimeSpan.FromMinutes(5), admissionRate: 5); // the room opens 15 minutes before
        var (a, b) = (Patient(await Users.GoogleCustomerAsync()), Patient(await Users.GoogleCustomerAsync()));
        var room = $"/api/launches/{id}/waiting-room";

        Assert.Equal("open", Text(await Users.Anonymous().GetJsonAsync($"/api/launches/{id}"), "waitingRoomState"));
        await (await a.SendAsync(HttpMethod.Get, room)).ExpectErrorAsync(404, "NOT_IN_QUEUE"); // open, no pass, no position

        var joined = await a.PostJsonAsync(room);
        Assert.Equal("queued", Text(joined, "state"));
        Assert.Equal(1, Cents(joined, "position"));
        Assert.InRange(Cents(joined, "pollAfterSeconds"), 4, 6);
        Assert.Equal("", Text(joined, "passToken"));
        Assert.Equal(1, Cents(await a.PostJsonAsync(room), "position")); // a second join keeps the first place (LCH-R06)
        Assert.Equal(1, Cents(await a.GetJsonAsync(room), "position"));

        // Before launch time the score is random in [0, 1): the second joiner is placed by it, so the two positions are 1 and 2 in some order.
        var second = await b.PostJsonAsync(room);
        Assert.Contains(Cents(second, "position"), new long[] { 1, 2 });
        var positions = new[] { Cents(await a.GetJsonAsync(room), "position"), Cents(await b.GetJsonAsync(room), "position") };
        Assert.Equal(new long[] { 1, 2 }, positions.Order().ToArray());
    }

    [Fact]
    public async Task AdmissionNeverPassesTheUnitsAvailable() // LLD 01 §6.4, §6.2 step 3, LR-06, L-08, LCH-R08, LCH-R09
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (id, _, _) = await Shop.LaunchAsync(admin, allocation: 1, purchaseLimit: 1, stock: 1, TimeSpan.FromSeconds(8), admissionRate: 5);
        var (a, b) = (Patient(await Users.GoogleCustomerAsync()), Patient(await Users.GoogleCustomerAsync()));
        var room = $"/api/launches/{id}/waiting-room";
        await a.PostJsonAsync(room);
        await b.PostJsonAsync(room);

        var (statusA, statusB) = await Poll.UntilAsync(
            async () => (await a.GetJsonAsync(room), await b.GetJsonAsync(room)),
            s => Text(s.Item1, "state") == "admitted" || Text(s.Item2, "state") == "admitted",
            "one of the two customers to be admitted",
            TimeSpan.FromSeconds(60));
        var (admitted, queued, winner) = Text(statusA, "state") == "admitted" ? (statusA, statusB, a) : (statusB, statusA, b);

        Assert.Matches(@"^[\w-]+\.[\w-]+$", Text(admitted, "passToken")); // base64url(payload) "." base64url(HMAC) (LLD 01 §4.3)
        var lifetime = Time(admitted, "passExpiresAt") - DateTimeOffset.UtcNow;
        Assert.InRange(lifetime, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(11)); // 10 minutes (LCH-R09)
        Assert.Equal(0, Cents(admitted, "position"));
        Assert.Equal(0, Cents(admitted, "pollAfterSeconds"));

        // One unit, so one pass: the other customer stays at the front of the queue (a pass outstanding uses the unit up).
        Assert.Equal("queued", Text(queued, "state"));
        Assert.Equal(1, Cents(queued, "position"));
        // The admitted customer's join returns the same pass.
        var again = await winner.PostJsonAsync(room);
        Assert.Equal("admitted", Text(again, "state"));
        Assert.Equal(Text(admitted, "passToken"), Text(again, "passToken"));
    }

    [Fact]
    public async Task JoinIsRateLimitedPerUser() // LLD 07 §4.2 wr-join (burst 3), §5.3 RATE_LIMITED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        await PublishAsync(admin, draft.Id); // not open: every join is a quick refusal that still counts
        var customer = await Users.GoogleCustomerAsync();

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? limited = null;
        for (var i = 0; i < 12 && limited is null; i++)
        {
            var response = await customer.Http.SendAsync(HttpMethod.Post, $"/api/launches/{draft.Id}/waiting-room");
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) limited = response;
            else await response.ExpectErrorAsync(400, "WAITING_ROOM_NOT_OPEN");
        }

        Assert.NotNull(limited);
        Assert.True(statuses.Count > 3, $"the burst is 3, so the first 3 joins pass: {string.Join(", ", statuses)}");
        Assert.NotNull(limited.Headers.RetryAfter);
        await limited.ExpectGatewayErrorAsync(429, "RATE_LIMITED");
    }

    [Fact]
    public async Task StatusIsRateLimitedPerUser() // LLD 07 §4.2 wr-status (burst 5), §5.3 RATE_LIMITED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var draft = await DraftAsync(admin);
        await PublishAsync(admin, draft.Id);
        var customer = await Users.GoogleCustomerAsync();

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? limited = null;
        for (var i = 0; i < 15 && limited is null; i++)
        {
            var response = await customer.Http.SendAsync(HttpMethod.Get, $"/api/launches/{draft.Id}/waiting-room");
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) limited = response;
            else Assert.Equal("not_open", Text(await Client.JsonAsync(response), "state"));
        }

        Assert.NotNull(limited);
        Assert.True(statuses.Count > 5, $"the burst is 5, so the first 5 statuses pass: {string.Join(", ", statuses)}");
        Assert.NotNull(limited.Headers.RetryAfter);
        await limited.ExpectGatewayErrorAsync(429, "RATE_LIMITED");
    }

    // ---- helpers ----

    private sealed record Draft(Guid Id, Guid ProductId, Guid SkuId);

    private static string Fill(string path)
    {
        var parts = path.Split("{id}");
        return parts[0] + string.Concat(parts.Skip(1).Select(p => Guid.NewGuid() + p));
    }

    private static object? BodyFor(string method) => method is "POST" or "PUT" ? new { } : null;

    /// <summary>A body that passes the validation of the route, so the answer is about the launch.</summary>
    private static object ValidBody(string path) => path switch
    {
        "/{id}/products" => new { productId = Guid.NewGuid(), purchaseLimit = 1 },
        "/{id}/skus" => new { skuId = Guid.NewGuid(), productId = Guid.NewGuid(), allocation = 1 },
        "/{id}/skus/{id}/allocation" => new { allocation = 1, version = 1 },
        "/{id}/products/{id}/purchase-limit" => new { purchaseLimit = 1, version = 1 },
        "/{id}/release-date" => new { releaseDate = DateTime.UtcNow.AddDays(9), version = 1 },
        "/{id}/launch-time" => new { launchTime = DateTime.UtcNow.AddDays(9), version = 1 },
        "/{id}/admission-rate" => new { admissionRate = 1, version = 1 },
        "/{id}/publish" => new { version = 1 },
        _ => throw new ArgumentOutOfRangeException(nameof(path), path, "no valid body for this route"),
    };

    private static DateTimeOffset Time(JsonElement e, string name) => DateTimeOffset.Parse(e.GetProperty(name).GetString()!);

    /// <summary>A customer client that waits out a 429, for polling the waiting room (one status call per 2 s after a burst of 5). Same token, own address.</summary>
    private static Client Patient(Customer customer) => new(Users.CustomerIp(), customer.Http.Token) { WaitOutRateLimit = true };

    private static async Task<JsonElement> CreateAsync(Staff staff, TimeSpan? opensIn = null, int rate = 5)
    {
        var launchTime = DateTime.UtcNow + (opensIn ?? TimeSpan.FromHours(2));
        return await staff.Http.PostJsonAsync(Admin, new { name = "e2e-launch-" + Users.UniqueSuffix(), launchTime, releaseDate = launchTime.AddDays(1), admissionRate = rate });
    }

    /// <summary>A draft launch (launch time in 2 hours) with one new product (limit 2) and one new SKU (allocation 5).</summary>
    private static async Task<Draft> DraftAsync(Staff admin)
    {
        var id = Guid.Parse(Id(await CreateAsync(admin)));
        var (productId, skuId) = await Shop.ProductAsync(admin, stock: 0, publish: false);
        await admin.Http.PostJsonAsync($"{Admin}/{id}/products", new { productId, purchaseLimit = 2 });
        await admin.Http.PostJsonAsync($"{Admin}/{id}/skus", new { skuId, productId, allocation = 5 });
        return new Draft(id, productId, skuId);
    }

    private static async Task<long> VersionAsync(Staff admin, Guid id) => Cents(await admin.Http.GetJsonAsync($"{Admin}/{id}"), "version");

    /// <summary>Sends an edit with the launch's current version (read just before), so a test names only what it changes.</summary>
    private static async Task<HttpResponseMessage> PutAsync(Staff admin, Guid id, string suffix, Func<long, object> body, HttpMethod? method = null) =>
        await admin.Http.SendAsync(method ?? HttpMethod.Put, $"{Admin}/{id}{suffix}", body(await VersionAsync(admin, id)));

    private static async Task<JsonElement> PublishAsync(Staff staff, Guid id) =>
        await Client.JsonAsync(await PutAsync(staff, id, "/publish", v => new { version = v }, HttpMethod.Post));

    /// <summary>The scheduler runs every 5 s (LLD 01 §6.1).</summary>
    private static Task<JsonElement> WaitForStageAsync(Staff admin, Guid id, string stage) =>
        Poll.UntilAsync(() => admin.Http.GetJsonAsync($"{Admin}/{id}"), l => Text(l, "stage") == stage, $"launch {id} to be {stage}", TimeSpan.FromSeconds(60));

    /// <summary>A launch that opened and then reached its release date. The release date is moved to just after the launch time, so the scheduler releases it.</summary>
    private static async Task<(Guid LaunchId, Guid ProductId, Guid SkuId)> ReleasedAsync(Staff admin)
    {
        var (id, productId, skuId) = await Shop.LaunchAsync(admin, allocation: 2, purchaseLimit: 1, stock: 2, TimeSpan.FromSeconds(6), admissionRate: 5);
        await WaitForStageAsync(admin, id, "preorder_open");
        await Db.BackdateAsync("bloom_launch", "UPDATE launches SET release_date = launch_time + interval '1 second' WHERE id = $1", id);
        await WaitForStageAsync(admin, id, "released");
        return (id, productId, skuId);
    }
}
