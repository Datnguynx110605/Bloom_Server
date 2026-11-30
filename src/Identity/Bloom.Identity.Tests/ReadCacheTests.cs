using System.Net;
using System.Text.Json;
using Bloom.Identity.Audit;
using Bloom.Identity.Caching;
using Bloom.Identity.Contracts;
using Bloom.Identity.Data;
using Bloom.Shared.Caching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bloom.Identity.Tests;

/// <summary>Cache-aside of <c>GetMe</c>, <c>ListAddresses</c>, <c>ListStaff</c> and <c>QueryAuditLog</c>, and the writers that drop them.</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewEmail() => $"{Guid.NewGuid():N}@example.com";

    private static Task<HttpResponseMessage> GetMeAsync(TestIdentity t, TestCaller caller) => t.SendAsync(HttpMethod.Get, "/api/me/profile", caller: caller);

    private static Task<HttpResponseMessage> ListAddressesAsync(TestIdentity t, TestCaller caller) => t.SendAsync(HttpMethod.Get, "/api/me/addresses", caller: caller);

    private static Task<HttpResponseMessage> UpsertAddressAsync(TestIdentity t, TestCaller caller, string? id = null, long version = 0, bool isDefault = false) =>
        t.SendAsync(HttpMethod.Put, "/api/me/addresses", new
        {
            id = id ?? "", version, recipient = "Ann Lee", line1 = "1 Main St", line2 = "", city = "Austin", state = "TX", zip = "78701", phone = "", isDefault,
        }, caller);

    private static Task<HttpResponseMessage> ListStaffAsync(TestIdentity t, TestCaller admin) => t.SendAsync(HttpMethod.Get, "/api/admin/staff/members", caller: admin);

    private static Task<HttpResponseMessage> QueryAuditAsync(TestIdentity t, TestCaller admin, string query = "") =>
        t.SendAsync(HttpMethod.Get, $"/api/admin/audit/entries{query}", caller: admin);

    private static async Task<TestCaller> AdminAsync(TestIdentity t) =>
        TestCaller.Staff((await Seed.StaffAsync(t, StaffRoles.Admin)).Account.Id, StaffRoles.Admin, t.Clock.GetUtcNow());

    private static async Task AssertGoneAsync(TestIdentity t, string key) => Assert.False(await t.Redis.KeyExistsAsync(key), $"{key} should have been dropped");

    private static async Task AssertCachedAsync(TestIdentity t, string key) => Assert.True(await t.Redis.KeyExistsAsync(key), $"{key} should be cached");

    [Fact]
    public async Task Get_me_hit_then_miss_metrics()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var account = await Seed.CustomerAsync(t);
        var caller = TestCaller.Customer(t, account);
        using var metrics = new MetricCapture(t.Services);

        await (await GetMeAsync(t, caller)).OkJsonAsync();
        await (await GetMeAsync(t, caller)).OkJsonAsync();

        Assert.Equal(1, metrics.Count("identity_read_seconds", ("endpoint", "get_me"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("identity_read_seconds", ("endpoint", "get_me"), ("cache", "hit")));
        var ttl = (await t.Redis.KeyTimeToLiveAsync(CacheKeys.Me(account.Id)))!.Value;
        Assert.InRange(ttl, TimeSpan.Zero, ReadCache.PerUser);
    }

    [Fact]
    public async Task Get_me_dropped_by_email_change_and_google_unlink()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var account = await Seed.CustomerAsync(t, googleSub: "sub-1");
        var caller = TestCaller.Customer(t, account);
        var me = await (await GetMeAsync(t, caller)).OkJsonAsync();
        Assert.True(me.GetProperty("googleLinked").GetBoolean());
        await AssertCachedAsync(t, CacheKeys.Me(account.Id));

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Delete, "/api/me/google", caller: caller)).StatusCode);

        await AssertGoneAsync(t, CacheKeys.Me(account.Id));
        Assert.False((await (await GetMeAsync(t, caller)).OkJsonAsync()).GetProperty("googleLinked").GetBoolean());

        var next = NewEmail();
        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Post, "/api/me/email", new { newEmail = next }, caller)).StatusCode);
        var code = await Outbox.LatestCodeAsync(t, next, "change_email");
        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Post, "/api/me/email/confirm", new { code }, caller)).StatusCode);

        await AssertGoneAsync(t, CacheKeys.Me(account.Id));
        Assert.Equal(next, (await (await GetMeAsync(t, caller)).OkJsonAsync()).GetProperty("email").GetString());
    }

    [Fact]
    public async Task List_addresses_dropped_by_upsert_and_delete()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var account = await Seed.CustomerAsync(t);
        var caller = TestCaller.Customer(t, account);
        var key = CacheKeys.Addresses(account.Id);
        Assert.Equal(0, (await (await ListAddressesAsync(t, caller)).OkJsonAsync()).GetProperty("addresses").GetArrayLength());
        await AssertCachedAsync(t, key);

        var id = (await (await UpsertAddressAsync(t, caller, isDefault: true)).OkJsonAsync()).GetProperty("id").GetString()!; // IN-TX, with default clearing

        await AssertGoneAsync(t, key);
        Assert.Equal(1, (await (await ListAddressesAsync(t, caller)).OkJsonAsync()).GetProperty("addresses").GetArrayLength());
        await AssertCachedAsync(t, key);

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Delete, $"/api/me/addresses/{id}", caller: caller)).StatusCode); // OUT

        await AssertGoneAsync(t, key);
        Assert.Equal(0, (await (await ListAddressesAsync(t, caller)).OkJsonAsync()).GetProperty("addresses").GetArrayLength());
    }

    [Fact]
    public async Task Rolled_back_upsert_keeps_the_cached_addresses()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var account = await Seed.CustomerAsync(t);
        var caller = TestCaller.Customer(t, account);
        await (await ListAddressesAsync(t, caller)).OkJsonAsync();

        await (await UpsertAddressAsync(t, caller, id: Guid.NewGuid().ToString("D"), version: 1)).ExpectErrorAsync(404, "NOT_FOUND"); // rolls back

        await AssertCachedAsync(t, CacheKeys.Addresses(account.Id));
    }

    [Fact]
    public async Task Delete_account_drops_me_and_addresses()
    {
        await using var order = await FakeOrder.StartAsync();
        await using var t = await TestIdentity.StartAsync(containers, o => o.Config["Identity:OrderUrl"] = order.Address.ToString());
        var account = await Seed.CustomerAsync(t);
        var caller = TestCaller.Customer(t, account);
        await (await UpsertAddressAsync(t, caller)).OkJsonAsync();
        await (await GetMeAsync(t, caller)).OkJsonAsync();
        await (await ListAddressesAsync(t, caller)).OkJsonAsync();
        await AssertCachedAsync(t, CacheKeys.Me(account.Id));
        await AssertCachedAsync(t, CacheKeys.Addresses(account.Id));

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Delete, "/api/me/account", caller: caller)).StatusCode);

        await AssertGoneAsync(t, CacheKeys.Me(account.Id));
        await AssertGoneAsync(t, CacheKeys.Addresses(account.Id));
    }

    [Fact]
    public async Task List_staff_dropped_by_role_change_and_staff_sign_in()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var admin = await AdminAsync(t);
        var (staff, secret) = await Seed.StaffAsync(t, StaffRoles.Support);
        var staffMe = TestCaller.Staff(staff.Id, StaffRoles.Support, t.Clock.GetUtcNow());
        await (await GetMeAsync(t, staffMe)).OkJsonAsync();
        await (await ListStaffAsync(t, admin)).OkJsonAsync();
        await AssertCachedAsync(t, CacheKeys.Staff);
        await AssertCachedAsync(t, CacheKeys.Me(staff.Id));

        var change = await t.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{staff.Id}/role", new { role = StaffRoles.Warehouse }, admin);
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);

        await AssertGoneAsync(t, CacheKeys.Staff);
        await AssertGoneAsync(t, CacheKeys.Me(staff.Id));
        Assert.Equal(StaffRoles.Warehouse, (await (await GetMeAsync(t, staffMe)).OkJsonAsync()).GetProperty("role").GetString());
        var listed = (await (await ListStaffAsync(t, admin)).OkJsonAsync()).GetProperty("staff").EnumerateArray().Single(s => s.GetProperty("accountId").GetString() == staff.Id.ToString());
        Assert.Equal(StaffRoles.Warehouse, listed.GetProperty("role").GetString());
        Assert.False(listed.TryGetProperty("lastSignInAt", out _));
        await AssertCachedAsync(t, CacheKeys.Staff);

        var challenge = (await (await t.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = staff.EmailNormalized, password = Seed.Password })).OkJsonAsync())
            .GetProperty("mfaChallengeId").GetString();
        var mfa = await t.SendAsync(HttpMethod.Post, "/api/auth/staff/mfa", new { mfaChallengeId = challenge, code = TestTotp.CodeAt(t, secret) });
        Assert.Equal(HttpStatusCode.OK, mfa.StatusCode);

        await AssertGoneAsync(t, CacheKeys.Staff);
        listed = (await (await ListStaffAsync(t, admin)).OkJsonAsync()).GetProperty("staff").EnumerateArray().Single(s => s.GetProperty("accountId").GetString() == staff.Id.ToString());
        Assert.True(listed.TryGetProperty("lastSignInAt", out _));
    }

    [Theory, InlineData("deactivate"), InlineData("reactivate"), InlineData("reset-mfa")]
    public async Task Staff_actions_drop_staff_and_audit(string action)
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var admin = await AdminAsync(t);
        var (staff, _) = await Seed.StaffAsync(t, StaffRoles.Support, status: action == "reactivate" ? AccountStatuses.Deactivated : AccountStatuses.Active);
        await (await ListStaffAsync(t, admin)).OkJsonAsync();
        await (await QueryAuditAsync(t, admin)).OkJsonAsync();
        await AssertCachedAsync(t, CacheKeys.Staff);
        await AssertCachedAsync(t, CacheKeys.Audit);

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{staff.Id}/{action}", new { }, admin)).StatusCode);

        await AssertGoneAsync(t, CacheKeys.Staff);
        await AssertGoneAsync(t, CacheKeys.Audit);
    }

    [Fact]
    public async Task Invite_staff_drops_audit_only()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var admin = await AdminAsync(t);
        await (await ListStaffAsync(t, admin)).OkJsonAsync();
        await (await QueryAuditAsync(t, admin)).OkJsonAsync();

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Post, "/api/admin/staff/invitations", new { email = NewEmail(), role = StaffRoles.Support }, admin)).StatusCode);

        await AssertGoneAsync(t, CacheKeys.Audit);
        await AssertCachedAsync(t, CacheKeys.Staff);
    }

    [Fact]
    public async Task Query_audit_log_pages_cached_and_dropped_by_audit_consumer()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var admin = await AdminAsync(t);
        var id = Guid.NewGuid();
        object Payload() => new
        {
            actorId = Guid.NewGuid(), actorRole = "admin", service = "catalog", action = "replay", targetType = "dead_letter", targetId = "q/1", details = new { count = 1 },
        };

        Assert.Empty((await (await QueryAuditAsync(t, admin, "?service=catalog")).OkJsonAsync()).GetProperty("entries").EnumerateArray());
        await (await QueryAuditAsync(t, admin, "?service=order")).OkJsonAsync();
        Assert.Equal(2, await t.Redis.HashLengthAsync(CacheKeys.Audit));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.Audit))!.Value, TimeSpan.Zero, ReadCache.Shared);

        await Consume.Async<AuditConsumer>(t, IdentityMessages.StaffActionRecorded, Payload(), id);

        await AssertGoneAsync(t, CacheKeys.Audit);
        Assert.Single((await (await QueryAuditAsync(t, admin, "?service=catalog")).OkJsonAsync()).GetProperty("entries").EnumerateArray());

        await Consume.Async<AuditConsumer>(t, IdentityMessages.StaffActionRecorded, Payload(), id); // a duplicate inserts nothing

        await AssertCachedAsync(t, CacheKeys.Audit);
    }

    [Fact]
    public async Task Worker_mode_connects_redis()
    {
        await using var worker = await TestIdentity.StartAsync(containers, o => o.Mode = "worker");
        Assert.NotNull(worker.Services.GetRequiredService<ReadCache>());
        await worker.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase().PingAsync();

        var e = Assert.Throws<InvalidOperationException>(() => new IdentityOptions { Mode = "worker", Database = "d", RabbitMq = "r" }.Validate());
        Assert.Contains("Identity:Redis", e.Message);
    }

    [Fact]
    public async Task Redis_down_reads_and_writes_still_work()
    {
        await using var t = await TestIdentity.StartAsync(containers, o => o.Config["Identity:Redis"] = "127.0.0.1:1,connectTimeout=200");
        var account = await Seed.CustomerAsync(t);
        var caller = TestCaller.Customer(t, account);
        var admin = await AdminAsync(t);
        var address = new Address { Id = Guid.CreateVersion7(), AccountId = account.Id, Recipient = "Ann", Line1 = "1 Main St", City = "Austin", State = "TX", Zip = "78701" };
        await using (var db = t.NewDb())
        {
            db.Addresses.Add(address);
            await db.SaveChangesAsync(Ct);
        }

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(account.Id.ToString("D"), (await (await GetMeAsync(t, caller)).OkJsonAsync()).GetProperty("accountId").GetString());
            Assert.Single((await (await ListStaffAsync(t, admin)).OkJsonAsync()).GetProperty("staff").EnumerateArray());
        }

        Assert.Equal(HttpStatusCode.OK, (await t.SendAsync(HttpMethod.Delete, $"/api/me/addresses/{address.Id}", caller: caller)).StatusCode);
        await using var check = t.NewDb();
        Assert.False(await check.Addresses.AnyAsync(a => a.Id == address.Id, Ct));
    }
}
