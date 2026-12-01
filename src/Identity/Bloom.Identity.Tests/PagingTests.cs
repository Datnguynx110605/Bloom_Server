using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bloom.Identity.Data;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Identity.Tests;

/// <summary>Cursor paging of the audit log on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private static AuditEntry Row(DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(), OccurredAt = at, ActorId = Guid.NewGuid(), ActorRole = "admin", Service = "identity", Action = "identity.staff-invited",
        TargetType = "staff_account", TargetId = "t-1", Details = """{"k":1}""",
    };

    private static async Task SeedAsync(TestIdentity t, params AuditEntry[] rows)
    {
        await using var db = t.NewDb();
        db.AuditEntries.AddRange(rows);
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<TestCaller> AdminAsync(TestIdentity t) =>
        TestCaller.Staff((await Seed.StaffAsync(t, StaffRoles.Admin)).Account.Id, StaffRoles.Admin, t.Clock.GetUtcNow());

    private static async Task<JsonElement> QueryAsync(TestIdentity t, TestCaller caller, string query)
    {
        var response = await t.SendAsync(HttpMethod.Get, $"/api/admin/audit/entries{query}", caller: caller);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string[] Ids(JsonElement page) => page.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();

    private static string Next(JsonElement page) => page.TryGetProperty("nextPageToken", out var next) ? next.GetString()! : "";

    [Fact]
    public async Task Ties_on_occurred_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var caller = await AdminAsync(t);
        await SeedAsync(t, Enumerable.Range(0, 5).Select(_ => Row(T0)).ToArray());
        await using var db = t.NewDb();
        var expected = (await db.AuditEntries.AsNoTracking().OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Select(a => a.Id).ToListAsync(Ct))
            .Select(id => id.ToString()).ToArray();

        var seen = new List<string>();
        var token = "";
        do
        {
            var page = await QueryAsync(t, caller, $"?pageSize=2&pageToken={Uri.EscapeDataString(token)}");
            seen.AddRange(Ids(page));
            token = Next(page);
        } while (token != "" && seen.Count <= expected.Length);

        Assert.Equal(expected, seen);
        Assert.Equal("", token);
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var caller = await AdminAsync(t);
        var foreign = PageToken.Encode("ledger", DateTimeOffset.UtcNow, Guid.NewGuid());

        var response = await t.SendAsync(HttpMethod.Get, $"/api/admin/audit/entries?pageToken={Uri.EscapeDataString(foreign)}", caller: caller);

        var info = await response.ExpectErrorAsync(400, "VALIDATION_FAILED");
        Assert.Equal("page_token", info.GetProperty("metadata").GetProperty("field").GetString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(PageToken.InvalidMessage, body.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Next_page_token_is_a_shared_codec_token()
    {
        await using var t = await TestIdentity.StartAsync(containers);
        var caller = await AdminAsync(t);
        await SeedAsync(t, Enumerable.Range(0, 3).Select(i => Row(T0.AddSeconds(i))).ToArray());

        var page = await QueryAsync(t, caller, "?pageSize=2");

        var last = page.GetProperty("entries").EnumerateArray().Last();
        var (at, id) = PageToken.Decode<DateTimeOffset, Guid>(Next(page), "audit");
        Assert.Equal(last.GetProperty("occurredAt").GetDateTimeOffset(), at);
        Assert.Equal(last.GetProperty("id").GetString(), id.ToString());
    }
}
