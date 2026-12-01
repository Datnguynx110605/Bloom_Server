using Bloom.Launch.Data;
using Bloom.Launch.Errors;
using Bloom.Shared.Paging;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Launch.Tests;

/// <summary>Cursor paging of <c>AdminListLaunches</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestLaunch.StartAsync(containers);
        for (var i = 0; i < 5; i++) await Seed.LaunchAsync(t, LaunchStages.Draft); // the clock stands still: one created_at for all
        await using var db = t.NewDb();
        var expected = (await db.Launches.AsNoTracking().OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).Select(l => l.Id).ToListAsync(Ct))
            .Select(id => id.ToString()).ToList();

        var seen = new List<string>();
        var token = "";
        do
        {
            var page = await t.Admin.AdminListLaunchesAsync(new() { PageSize = 2, PageToken = token }, Api.Staff(), cancellationToken: Ct).ResponseAsync;
            seen.AddRange(page.Launches.Select(l => l.Id));
            token = page.NextPageToken;
        } while (token != "" && seen.Count <= expected.Count);

        Assert.Equal(expected, seen);
        Assert.Equal("", token);
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestLaunch.StartAsync(containers);
        var foreign = PageToken.Encode("ledger", DateTimeOffset.UtcNow, Guid.NewGuid());

        var e = await Assert.ThrowsAsync<RpcException>(() => t.Admin.AdminListLaunchesAsync(new() { PageToken = foreign }, Api.Staff(), cancellationToken: Ct).ResponseAsync);

        var info = Rpc.Info(e);
        Assert.Equal(LaunchErrors.ValidationFailed, info.Reason);
        Assert.Equal("page_token", info.Metadata["field"]);
        Assert.Equal(PageToken.InvalidMessage, e.Status.Detail);
    }

    [Fact]
    public async Task Next_page_token_is_a_shared_codec_token()
    {
        await using var t = await TestLaunch.StartAsync(containers);
        for (var i = 0; i < 3; i++)
        {
            await Seed.LaunchAsync(t, LaunchStages.Draft);
            t.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var page = await t.Admin.AdminListLaunchesAsync(new() { PageSize = 2 }, Api.Staff(), cancellationToken: Ct).ResponseAsync;

        var last = page.Launches[^1];
        var (at, id) = PageToken.Decode<DateTimeOffset, Guid>(page.NextPageToken, "launches");
        await using var db = t.NewDb();
        Assert.Equal(await db.Launches.AsNoTracking().Where(l => l.Id == id).Select(l => l.CreatedAt).SingleAsync(Ct), at);
        Assert.Equal(last.Id, id.ToString());
    }
}
