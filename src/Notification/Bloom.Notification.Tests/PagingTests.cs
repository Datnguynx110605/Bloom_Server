using System.Net;
using System.Text.Json;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Notification.Tests;

/// <summary>Cursor paging of <c>ListNotifications</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> GetAsync(HttpClient client, string token, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = await client.GetAsync($"/api/notifications?page_token={Uri.EscapeDataString(token)}", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(status == response.StatusCode, $"Expected HTTP {(int)status} but got {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string[] Ids(JsonElement page) => page.GetProperty("notifications").EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToArray();

    private static string Next(JsonElement page) => page.GetProperty("nextPageToken").GetString()!;

    private static void AssertInvalidToken(JsonElement error)
    {
        var info = error.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("@type").GetString() == "type.googleapis.com/google.rpc.ErrorInfo");
        Assert.Equal("VALIDATION_FAILED", info.GetProperty("reason").GetString());
        Assert.Equal("page_token", info.GetProperty("metadata").GetProperty("field").GetString());
        Assert.Equal(PageToken.InvalidMessage, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var account = Guid.NewGuid();
        var start = (await t.DbNowAsync()).AddHours(-1);
        start = new DateTimeOffset(start.Ticks - start.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        // 25 rows newest first; positions 19-23 share one timestamp, so the tie straddles the break after position 20
        foreach (var p in Enumerable.Range(1, 25)) await Seed.NotificationAsync(t, account, start.AddSeconds(-(p is >= 19 and <= 23 ? 19 : p)));
        await using var db = t.NewDb();
        var expected = (await db.Notifications.AsNoTracking().Where(n => n.AccountId == account).OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Select(n => n.Id).ToListAsync(Ct)).Select(id => id.ToString("D")).ToList();
        using var client = t.CustomerClient(account);

        var seen = new List<string>();
        var pages = 0;
        var token = "";
        do
        {
            var page = await GetAsync(client, token);
            seen.AddRange(Ids(page));
            token = Next(page);
            pages++;
        } while (token != "" && pages < 5);

        Assert.Equal(2, pages);
        Assert.Equal(expected, seen);
        Assert.Equal("", token);
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestNotification.StartAsync(containers);
        using var client = t.CustomerClient(Guid.NewGuid());

        AssertInvalidToken(await GetAsync(client, PageToken.Encode("ledger", DateTimeOffset.UtcNow, Guid.NewGuid()), HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Unreadable_token_has_the_shared_message()
    {
        await using var t = await TestNotification.StartAsync(containers);
        using var client = t.CustomerClient(Guid.NewGuid());

        AssertInvalidToken(await GetAsync(client, "!!!", HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task Next_page_token_is_a_shared_codec_token()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var account = Guid.NewGuid();
        var start = (await t.DbNowAsync()).AddHours(-1);
        foreach (var p in Enumerable.Range(1, 21)) await Seed.NotificationAsync(t, account, start.AddSeconds(-p));
        using var client = t.CustomerClient(account);

        var page = await GetAsync(client, "");

        var last = page.GetProperty("notifications").EnumerateArray().Last();
        var (at, id) = PageToken.Decode<DateTimeOffset, Guid>(Next(page), "notifications");
        Assert.Equal(last.GetProperty("createdAt").GetDateTimeOffset().UtcTicks / 10, at.UtcTicks / 10);
        Assert.Equal(last.GetProperty("id").GetString(), id.ToString("D"));
    }
}
