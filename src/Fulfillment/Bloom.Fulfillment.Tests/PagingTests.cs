using Bloom.Fulfillment.Caching;
using Bloom.Fulfillment.Data;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Fulfillment.Tests;

/// <summary>Cursor paging of <c>ListMyReturns</c>, <c>ListReturns</c>, <c>ListPackTasks</c> and <c>ListDeliveryFailures</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Base = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TestCaller Warehouse = TestCaller.Staff("warehouse");
    private static readonly TestCaller Support = TestCaller.Staff("support");
    private const string Admin = "/api/admin/fulfillment";

    /// <summary>Inserts <paramref name="count"/> returns of <paramref name="account"/>; <paramref name="step"/> zero gives every one the same <c>created_at</c>.</summary>
    private static async Task SeedReturnsAsync(TestFulfillment t, int count, Guid account, string status = ReturnStatuses.Requested, TimeSpan step = default)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
        {
            var at = Base + step * i;
            db.ReturnRequests.Add(new ReturnRequest { Id = Guid.NewGuid(), OrderId = Guid.NewGuid(), AccountId = account, Status = status, ExpiresAt = at.AddDays(14), CreatedAt = at, UpdatedAt = at });
        }
        await db.SaveChangesAsync(Ct);
    }

    private static async Task SeedTasksAsync(TestFulfillment t, int count, string status = TaskStatuses.Pending, TimeSpan step = default)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
        {
            var at = Base + step * i;
            db.PackTasks.Add(new PackTask
            {
                Id = Guid.NewGuid(),
                RefId = Guid.NewGuid(),
                OrderId = Guid.NewGuid(),
                Kind = TaskKinds.Order,
                Status = status,
                CreatedAt = at,
                UpdatedAt = at,
            });
        }
        await db.SaveChangesAsync(Ct);
    }

    private static async Task SeedFailuresAsync(TestFulfillment t, int count, string status = FailureStatuses.PossiblyLost, TimeSpan step = default)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
        {
            var at = Base + step * i;
            var shipment = new Shipment
            {
                Id = Guid.NewGuid(),
                OrderId = Guid.NewGuid(),
                Direction = Directions.Outbound,
                Service = ShippingOptions.Standard,
                Status = ShipmentStatuses.HandedOver,
                NextAttemptAt = at,
                CreatedAt = at,
            };
            db.Shipments.Add(shipment);
            db.DeliveryFailures.Add(new DeliveryFailure { ShipmentId = shipment.Id, Kind = FailureKinds.Lost, Status = status, PreviousStatus = ShipmentStatuses.HandedOver, CreatedAt = at, UpdatedAt = at });
        }
        await db.SaveChangesAsync(Ct);
    }

    private static List<string> AsIds(IEnumerable<Guid> ids) => [.. ids.Select(id => id.ToString("D"))];

    /// <summary>One page at <paramref name="size"/> after <paramref name="token"/>: the <paramref name="idField"/> of each item and <c>nextPageToken</c> ("" when absent).</summary>
    private static async Task<(List<string> Ids, string Next)> GetPageAsync(TestFulfillment t, string path, TestCaller caller, int size, string token, string idField, string query = "")
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{path}?pageSize={size}&pageToken={Uri.EscapeDataString(token)}{query}", caller: caller);
        var body = await response.OkJsonAsync();
        return ([.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(idField).GetString()!)],
            body.TryGetProperty("nextPageToken", out var next) ? next.GetString()! : "");
    }

    /// <summary>Follows <c>nextPageToken</c> to the end at <paramref name="size"/>; returns the ids seen and the page sizes.</summary>
    private static async Task<(List<string> Ids, List<int> Sizes, List<string> Tokens)> WalkAsync(TestFulfillment t, string path, TestCaller caller, int size, string idField = "id", string query = "")
    {
        List<string> ids = [], tokens = [];
        List<int> sizes = [];
        var token = "";
        do
        {
            var (page, next) = await GetPageAsync(t, path, caller, size, token, idField, query);
            ids.AddRange(page);
            sizes.Add(page.Count);
            tokens.Add(next);
            token = next;
        } while (token != "" && sizes.Count < 20); // a loop that never ends fails on the counts instead of hanging
        return (ids, sizes, tokens);
    }

    [Fact]
    public async Task My_returns_walk_three_pages()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedReturnsAsync(t, 5, account, step: TimeSpan.FromMinutes(1));
        await SeedReturnsAsync(t, 2, Guid.NewGuid(), step: TimeSpan.FromMinutes(1)); // another account's returns never show

        var (ids, sizes, tokens) = await WalkAsync(t, "/api/returns", TestCaller.Customer(account), 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.True(tokens[0] != "" && tokens[1] != "" && tokens[2] == "");
        Assert.Equal(AsIds(await db.ReturnRequests.Where(r => r.AccountId == account).OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Select(r => r.Id).ToListAsync(Ct)), ids); // newest first
        Assert.Equal(5, ids.Distinct().Count());
    }

    [Fact]
    public async Task Returns_walk_three_pages()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedReturnsAsync(t, 5, Guid.NewGuid(), step: TimeSpan.FromMinutes(1));

        var (ids, sizes, tokens) = await WalkAsync(t, $"{Admin}/returns", Support, 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.True(tokens[0] != "" && tokens[1] != "" && tokens[2] == "");
        Assert.Equal(AsIds(await db.ReturnRequests.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(Ct)), ids); // oldest first
    }

    [Fact]
    public async Task Pack_tasks_walk_three_pages()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedTasksAsync(t, 5, step: TimeSpan.FromMinutes(1));

        var (ids, sizes, tokens) = await WalkAsync(t, $"{Admin}/tasks", Warehouse, 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.True(tokens[0] != "" && tokens[1] != "" && tokens[2] == "");
        Assert.Equal(AsIds(await db.PackTasks.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct)), ids);
    }

    [Fact]
    public async Task Delivery_failures_walk_three_pages()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedFailuresAsync(t, 5, step: TimeSpan.FromMinutes(1));

        var (ids, sizes, tokens) = await WalkAsync(t, $"{Admin}/failures", Support, 2, "shipmentId");

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.True(tokens[0] != "" && tokens[1] != "" && tokens[2] == "");
        Assert.Equal(AsIds(await db.DeliveryFailures.OrderBy(f => f.CreatedAt).ThenBy(f => f.ShipmentId).Select(f => f.ShipmentId).ToListAsync(Ct)), ids);
    }

    [Fact]
    public async Task My_returns_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedReturnsAsync(t, 5, account); // one created_at for all

        var (ids, sizes, _) = await WalkAsync(t, "/api/returns", TestCaller.Customer(account), 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.Equal(AsIds(await db.ReturnRequests.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Select(r => r.Id).ToListAsync(Ct)), ids);
    }

    [Fact]
    public async Task Returns_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedReturnsAsync(t, 5, Guid.NewGuid(), ReturnStatuses.Received);
        await SeedReturnsAsync(t, 2, Guid.NewGuid()); // another status: the filter keeps them out

        var filtered = await WalkAsync(t, $"{Admin}/returns", Support, 2, query: "&status=received");
        var all = await WalkAsync(t, $"{Admin}/returns", Support, 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], filtered.Sizes);
        Assert.Equal(AsIds(await db.ReturnRequests.Where(r => r.Status == ReturnStatuses.Received).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(Ct)), filtered.Ids);
        Assert.Equal(AsIds(await db.ReturnRequests.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(Ct)), all.Ids);
    }

    [Fact]
    public async Task Pack_tasks_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedTasksAsync(t, 5, TaskStatuses.Packing);
        await SeedTasksAsync(t, 2);

        var filtered = await WalkAsync(t, $"{Admin}/tasks", Warehouse, 2, query: "&status=packing");
        var all = await WalkAsync(t, $"{Admin}/tasks", Warehouse, 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], filtered.Sizes);
        Assert.Equal(AsIds(await db.PackTasks.Where(p => p.Status == TaskStatuses.Packing).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct)), filtered.Ids);
        Assert.Equal(AsIds(await db.PackTasks.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.Id).ToListAsync(Ct)), all.Ids);
    }

    [Fact]
    public async Task Delivery_failures_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedFailuresAsync(t, 5, FailureStatuses.Confirmed);
        await SeedFailuresAsync(t, 2);

        var filtered = await WalkAsync(t, $"{Admin}/failures", Support, 2, "shipmentId", "&status=confirmed");
        var all = await WalkAsync(t, $"{Admin}/failures", Support, 2, "shipmentId");

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], filtered.Sizes);
        Assert.Equal(AsIds(await db.DeliveryFailures.Where(f => f.Status == FailureStatuses.Confirmed).OrderBy(f => f.CreatedAt).ThenBy(f => f.ShipmentId).Select(f => f.ShipmentId).ToListAsync(Ct)), filtered.Ids);
        Assert.Equal(AsIds(await db.DeliveryFailures.OrderBy(f => f.CreatedAt).ThenBy(f => f.ShipmentId).Select(f => f.ShipmentId).ToListAsync(Ct)), all.Ids);
    }

    [Fact]
    public async Task Pack_tasks_cancelled_before_arrival_never_appear()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var tasks = Enumerable.Range(0, 3).Select(i => new PackTask
        {
            Id = Guid.NewGuid(),
            RefId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            Kind = TaskKinds.Order,
            Status = i == 1 ? TaskStatuses.Cancelled : TaskStatuses.Pending,
            CancelledBeforeArrival = i == 1,
            CreatedAt = Base.AddMinutes(i),
            UpdatedAt = Base.AddMinutes(i),
        }).ToList();
        await using (var db = t.NewDb())
        {
            db.PackTasks.AddRange(tasks);
            await db.SaveChangesAsync(Ct);
        }

        var (ids, sizes, _) = await WalkAsync(t, $"{Admin}/tasks", Warehouse, 1);

        Assert.Equal([1, 1], sizes);
        Assert.Equal(AsIds([tasks[0].Id, tasks[2].Id]), ids); // the marker between them is skipped
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedReturnsAsync(t, 3, account, step: TimeSpan.FromMinutes(1));
        var (_, mine) = await GetPageAsync(t, "/api/returns", TestCaller.Customer(account), 1, "", "id");
        Assert.NotEqual("", mine);

        foreach (var token in new[] { mine, "!!!" }) // a returns.mine token; not base64url
            foreach (var (path, caller) in new[] { ($"{Admin}/returns", Support), ($"{Admin}/tasks", Warehouse), ($"{Admin}/failures", Support) })
                await AssertBadTokenAsync(t, path, caller, token);
        await AssertBadTokenAsync(t, "/api/returns", TestCaller.Customer(account), "!!!");
    }

    private static async Task AssertBadTokenAsync(TestFulfillment t, string path, TestCaller caller, string token)
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{path}?pageToken={Uri.EscapeDataString(token)}", caller: caller);
        await response.ExpectValidationAsync("page_token");
        Assert.Contains(PageToken.InvalidMessage, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Pages_are_separate_cache_fields()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        await SeedReturnsAsync(t, 3, Guid.NewGuid(), step: TimeSpan.FromMinutes(1));

        var (_, next) = await GetPageAsync(t, $"{Admin}/returns", Support, 2, "", "id");
        await GetPageAsync(t, $"{Admin}/returns", Support, 2, next, "id");

        var fields = (await t.Redis.HashKeysAsync(CacheKeys.Returns)).Select(f => (string?)f).Order().ToList();
        Assert.Equal([":2:", ":2:" + next], fields);
    }
}
