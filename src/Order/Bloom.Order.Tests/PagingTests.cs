using Bloom.Order.Api;
using Bloom.Order.Caching;
using Bloom.Order.Contracts;
using Bloom.Order.Data;
using Bloom.Shared.Paging;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Order.Tests;

/// <summary>Cursor paging of <c>ListMyOrders</c>, <c>SearchOrders</c> and <c>ListCoupons</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Base = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Inserts <paramref name="count"/> orders; <paramref name="step"/> zero gives every one the same <c>created_at</c>.</summary>
    private static async Task SeedOrdersAsync(TestOrder t, int count, Guid account, string status = OrderStatuses.PendingPayment, TimeSpan step = default)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
        {
            var at = Base + step * i;
            db.Orders.Add(new OrderRow
            {
                Id = Guid.NewGuid(),
                Number = "BLM-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                AccountId = account,
                Kind = OrderKinds.Regular,
                Status = status,
                ShippingOption = ShippingOptions.Standard,
                ShipTo = new ShipToV1("Ann", ["1 Main St"], "Austin", "TX", "78701", "+15125550100"),
                Currency = "USD",
                CreatedAt = at,
                UpdatedAt = at,
            });
        }
        await db.SaveChangesAsync(Ct);
    }

    private static async Task SeedCouponsAsync(TestOrder t, int count)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
        {
            db.Coupons.Add(new Data.Coupon
            {
                Id = Guid.NewGuid(),
                CodeNormalized = "C" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                CodeDisplay = "c",
                Type = CouponTypes.Percent,
                Value = 10,
                Scope = CouponScopes.Order,
                Active = true,
                CreatedAt = Base,
                UpdatedAt = Base,
            });
        }
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The ids of <paramref name="rows"/> in PostgreSQL's <c>created_at DESC, id DESC</c> order.</summary>
    private static async Task<List<string>> SqlOrderAsync(TestOrder t, IQueryable<OrderRow> rows) =>
        [.. (await rows.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Select(o => o.Id).ToListAsync(Ct)).Select(id => id.ToString("D"))];

    /// <summary>Follows <c>next_page_token</c> to the end at <paramref name="size"/>; returns the ids seen and the page sizes.</summary>
    private static async Task<(List<string> Ids, List<int> Sizes, List<string> Tokens)> WalkAsync(int size, Func<string, Task<(List<string> Ids, string Next)>> read)
    {
        List<string> ids = [], tokens = [];
        List<int> sizes = [];
        var token = "";
        do
        {
            var (page, next) = await read(token);
            ids.AddRange(page);
            sizes.Add(page.Count);
            tokens.Add(next);
            token = next;
        } while (token != "" && sizes.Count < 20); // a loop that never ends fails on the counts instead of hanging
        return (ids, sizes, tokens);
    }

    private static Func<string, Task<(List<string>, string)>> MyOrders(TestOrder t, Guid account, int size) => async token =>
    {
        var page = await t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = size, PageToken = token }, TestCaller.Customer(account).Call());
        return ([.. page.Items.Select(i => i.Id)], page.NextPageToken);
    };

    private static Func<string, Task<(List<string>, string)>> Search(TestOrder t, int size, Action<SearchOrdersRequest>? filter = null) => async token =>
    {
        var request = new SearchOrdersRequest { PageSize = size, PageToken = token };
        filter?.Invoke(request);
        var page = await t.Rpc.Staff.SearchOrdersAsync(request, TestCaller.Staff("support").Call());
        return ([.. page.Items.Select(i => i.Id)], page.NextPageToken);
    };

    private static Func<string, Task<(List<string>, string)>> Coupons(TestOrder t, int size) => async token =>
    {
        var page = await t.Rpc.Staff.ListCouponsAsync(new ListCouponsRequest { PageSize = size, PageToken = token }, TestCaller.Staff("admin").Call());
        return ([.. page.Items.Select(i => i.Id)], page.NextPageToken);
    };

    [Fact]
    public async Task My_orders_walk_three_pages()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedOrdersAsync(t, 5, account, step: TimeSpan.FromMinutes(1));
        await SeedOrdersAsync(t, 2, Guid.NewGuid(), step: TimeSpan.FromMinutes(1)); // another account's orders never show

        var (ids, sizes, tokens) = await WalkAsync(2, MyOrders(t, account, 2));

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.True(tokens[0] != "" && tokens[1] != "" && tokens[2] == "");
        Assert.Equal(await SqlOrderAsync(t, db.Orders.Where(o => o.AccountId == account)), ids); // newest first, no repeat
        Assert.Equal(5, ids.Distinct().Count());
    }

    [Fact]
    public async Task Ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestOrder.StartAsync(containers);
        await SeedOrdersAsync(t, 5, Guid.NewGuid(), OrderStatuses.Paid); // one created_at for all
        await SeedOrdersAsync(t, 2, Guid.NewGuid()); // another status: the filter keeps them out
        await SeedCouponsAsync(t, 5);
        await using var db = t.NewDb();

        var orders = await WalkAsync(2, Search(t, 2, r => r.Status = OrderStatuses.Paid));
        var coupons = await WalkAsync(2, Coupons(t, 2));

        Assert.Equal(await SqlOrderAsync(t, db.Orders.Where(o => o.Status == OrderStatuses.Paid)), orders.Ids);
        Assert.Equal([2, 2, 1], orders.Sizes);
        Assert.Equal([.. (await db.Coupons.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).Select(c => c.Id).ToListAsync(Ct)).Select(id => id.ToString("D"))], coupons.Ids);
        Assert.Equal([2, 2, 1], coupons.Sizes);
    }

    [Fact]
    public async Task Search_orders_unfiltered_and_by_account_page_the_same_way()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedOrdersAsync(t, 4, account, step: TimeSpan.FromMinutes(1));
        await SeedOrdersAsync(t, 3, Guid.NewGuid(), OrderStatuses.Paid, TimeSpan.FromMinutes(1));
        await using var db = t.NewDb();

        var all = await WalkAsync(3, Search(t, 3));
        var mine = await WalkAsync(3, Search(t, 3, r => r.AccountId = account.ToString("D")));

        Assert.Equal(await SqlOrderAsync(t, db.Orders), all.Ids);
        Assert.Equal([3, 3, 1], all.Sizes);
        Assert.Equal(await SqlOrderAsync(t, db.Orders.Where(o => o.AccountId == account)), mine.Ids);
        Assert.Equal([3, 1], mine.Sizes);
    }

    [Fact]
    public async Task My_orders_token_is_refused_by_search_orders()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedOrdersAsync(t, 3, account, step: TimeSpan.FromMinutes(1));
        var mine = await t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = 1 }, TestCaller.Customer(account).Call());
        Assert.NotEqual("", mine.NextPageToken);

        await AssertBadTokenAsync(t.Rpc.Staff.SearchOrdersAsync(new SearchOrdersRequest { PageToken = mine.NextPageToken }, TestCaller.Staff("support").Call()));
    }

    [Fact]
    public async Task Unreadable_token_is_refused()
    {
        await using var t = await TestOrder.StartAsync(containers);

        foreach (var token in new[] { "!!!", PageToken.Encode("launches", DateTimeOffset.UtcNow, Guid.NewGuid()) }) // not base64url; another list's
        {
            await AssertBadTokenAsync(t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageToken = token }, TestCaller.Customer().Call()));
            await AssertBadTokenAsync(t.Rpc.Staff.SearchOrdersAsync(new SearchOrdersRequest { PageToken = token }, TestCaller.Staff("support").Call()));
            await AssertBadTokenAsync(t.Rpc.Staff.ListCouponsAsync(new ListCouponsRequest { PageToken = token }, TestCaller.Staff("admin").Call()));
        }
    }

    [Fact]
    public async Task Page_size_bounds_unchanged()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedOrdersAsync(t, 51, account, step: TimeSpan.FromSeconds(1));

        var page = await t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest(), TestCaller.Customer(account).Call()); // 0 is 50

        Assert.Equal(50, page.Items.Count);
        Assert.NotEqual("", page.NextPageToken);
        foreach (var size in new[] { 101, -1 })
        {
            await AssertBadSizeAsync(t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = size }, TestCaller.Customer(account).Call()));
            await AssertBadSizeAsync(t.Rpc.Staff.SearchOrdersAsync(new SearchOrdersRequest { PageSize = size }, TestCaller.Staff("support").Call()));
            await AssertBadSizeAsync(t.Rpc.Staff.ListCouponsAsync(new ListCouponsRequest { PageSize = size }, TestCaller.Staff("admin").Call()));
        }
    }

    [Fact]
    public async Task My_orders_pages_are_separate_cache_fields()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await SeedOrdersAsync(t, 3, account, step: TimeSpan.FromMinutes(1));

        var first = await t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = 2 }, TestCaller.Customer(account).Call());
        await t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = 2, PageToken = first.NextPageToken }, TestCaller.Customer(account).Call());

        await t.CacheSettledAsync(); // a miss stores fire-and-forget
        var fields = (await t.Redis.HashKeysAsync(CacheKeys.Orders(account))).Select(f => (string?)f).Order().ToList();
        Assert.Equal(["2:", "2:" + first.NextPageToken], fields);
    }

    private static async Task AssertBadTokenAsync<T>(AsyncUnaryCall<T> call)
    {
        var e = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
        var info = Rpc.Info(e);
        Assert.Equal(("VALIDATION_FAILED", "page_token"), (info.Reason, info.Metadata["field"]));
        Assert.Equal(PageToken.InvalidMessage, e.Status.Detail);
    }

    private static async Task AssertBadSizeAsync<T>(AsyncUnaryCall<T> call) =>
        Assert.Equal("page_size", (await Rpc.FailsAsync(call, "VALIDATION_FAILED")).Metadata["field"]);
}
