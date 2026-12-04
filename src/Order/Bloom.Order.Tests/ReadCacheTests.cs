using System.Text.Json;
using Bloom.Catalog.Contracts;
using Bloom.Fulfillment.Contracts;
using Bloom.Identity.Contracts;
using Bloom.Order.Api;
using Bloom.Order.Caching;
using Bloom.Order.Consumers;
using Bloom.Order.Data;
using Bloom.Payment.Contracts;
using Bloom.Shared.Caching;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using static Bloom.Order.Tests.Seed;
using ApiOrder = Bloom.Order.Api.Order;

namespace Bloom.Order.Tests;

/// <summary>Cache-aside of <c>GetCart</c> (rows only), <c>GetOrder</c>, <c>ListMyOrders</c> and <c>GetCheckoutSettings</c>, and the writers that drop them.</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> GetCartAsync(TestOrder t, TestCaller caller) => t.SendAsync(HttpMethod.Get, "/api/cart", caller: caller);

    private static JsonElement[] Lines(JsonElement cart) => cart.TryGetProperty("lines", out var l) ? [.. l.EnumerateArray()] : [];

    private static AsyncUnaryCall<ApiOrder> CustomerOrder(TestOrder t, Guid account, Guid orderId) =>
        t.Rpc.Customer.GetOrderAsync(new GetOrderRequest { OrderId = orderId.ToString("D") }, TestCaller.Customer(account).Call());

    private static AsyncUnaryCall<ApiOrder> StaffOrder(TestOrder t, Guid orderId) =>
        t.Rpc.Staff.GetOrderAsync(new GetOrderRequest { OrderId = orderId.ToString("D") }, TestCaller.Staff("support").Call());

    private static AsyncUnaryCall<ListOrdersResponse> List(TestOrder t, Guid account, int pageSize = 0) =>
        t.Rpc.Customer.ListMyOrdersAsync(new ListMyOrdersRequest { PageSize = pageSize }, TestCaller.Customer(account).Call());

    private static async Task AssertGoneAsync(TestOrder t, params RedisKey[] keys)
    {
        foreach (var key in keys) Assert.False(await t.Redis.KeyExistsAsync(key), $"{key} should have been dropped");
    }

    private static async Task AssertCachedAsync(TestOrder t, params RedisKey[] keys)
    {
        await t.CacheSettledAsync(); // a miss stores fire-and-forget
        foreach (var key in keys) Assert.True(await t.Redis.KeyExistsAsync(key), $"{key} should be cached");
    }

    /// <summary>A <c>pending_payment</c> order of one device (2 x 1000); the account's cart stays behind.</summary>
    private static async Task<(Guid Account, Guid OrderId)> PlacedAsync(TestOrder t, Guid? account = null)
    {
        var id = account ?? Guid.NewGuid();
        await CartAsync(t, id, (Device(t.Upstreams, 1000), 2, null));
        return (id, Guid.Parse((await CheckoutAsync(t, id)).OrderId));
    }

    private static async Task<(Guid Account, Guid OrderId)> PaidAsync(TestOrder t)
    {
        var placed = await PlacedAsync(t);
        await SucceededAsync(t, placed.OrderId);
        return placed;
    }

    [Fact]
    public async Task Get_cart_caches_rows_but_prices_stay_live()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var caller = TestCaller.Customer();
        var device = Device(t.Upstreams, 1000);
        await CartAsync(t, caller.Id, (device, 2, null));
        using var metrics = new MetricCapture(t.Services);

        var first = await (await GetCartAsync(t, caller)).OkJsonAsync();
        var repriced = device.Clone();
        repriced.PriceCents = 1500;
        t.Upstreams.Sku(repriced);
        var second = await (await GetCartAsync(t, caller)).OkJsonAsync();

        Assert.Equal("1000", Assert.Single(Lines(first)).GetProperty("priceCents").GetString());
        Assert.Equal("1500", Assert.Single(Lines(second)).GetProperty("priceCents").GetString());
        Assert.Equal(2, t.Upstreams.Count("GetPricing")); // prices and availability are live on every call (CHK-R18)
        Assert.Equal(2, t.Upstreams.Count("GetAvailability"));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_cart"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_cart"), ("cache", "hit")));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.Cart(caller.Id)))!.Value, TimeSpan.Zero, ReadCache.PerUser);
    }

    [Fact]
    public async Task Empty_cart_is_cached_and_makes_no_upstream_call()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var caller = TestCaller.Customer();
        using var metrics = new MetricCapture(t.Services);

        await (await GetCartAsync(t, caller)).OkJsonAsync();
        Assert.Empty(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));

        await AssertCachedAsync(t, CacheKeys.Cart(caller.Id));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_cart"), ("cache", "hit")));
        Assert.Equal(0, t.Upstreams.Count("GetPricing"));
    }

    [Fact]
    public async Task Cart_writes_drop_cart()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var caller = TestCaller.Customer();
        var device = Device(t.Upstreams, 1000);
        var key = CacheKeys.Cart(caller.Id);

        await GetCartAsync(t, caller);
        await AssertCachedAsync(t, key);
        using (var add = await t.SendAsync(HttpMethod.Put, "/api/cart/lines", new { kind = device.Kind, skuId = device.SkuId, quantity = 2, version = 0 }, caller))
            await add.OkJsonAsync();
        await AssertGoneAsync(t, key);
        Assert.Single(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));

        await AssertCachedAsync(t, key);
        using (var remove = await t.SendAsync(HttpMethod.Delete, "/api/cart/lines/1?version=1", caller: caller))
            await remove.OkJsonAsync();
        await AssertGoneAsync(t, key);
        Assert.Empty(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));
    }

    [Fact]
    public async Task Payment_succeeded_drops_cart()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        var caller = TestCaller.Customer(account);
        Assert.Single(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));
        await AssertCachedAsync(t, CacheKeys.Cart(account));

        await SucceededAsync(t, orderId);

        await AssertGoneAsync(t, CacheKeys.Cart(account));
        Assert.Empty(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));
    }

    [Fact]
    public async Task Get_order_cached_for_owner_is_not_found_for_another_customer()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        using var metrics = new MetricCapture(t.Services);

        var first = await CustomerOrder(t, account, orderId);
        var second = await CustomerOrder(t, account, orderId);

        Assert.Equal(first, second);
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_order"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_order"), ("cache", "hit")));
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId));
        await AssertGoneAsync(t, CacheKeys.StaffOrder(orderId)); // the views are separate
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.CustomerOrder(orderId)))!.Value, TimeSpan.Zero, ReadCache.PerUser);

        // The entry is there: only the check against the caller keeps the order from another customer.
        var stranger = Guid.NewGuid();
        var foreign = await Assert.ThrowsAsync<RpcException>(() => CustomerOrder(t, stranger, orderId).ResponseAsync);
        var unknown = await Assert.ThrowsAsync<RpcException>(() => CustomerOrder(t, stranger, Guid.NewGuid()).ResponseAsync);
        Assert.Equal((StatusCode.NotFound, "NOT_FOUND"), (foreign.StatusCode, Rpc.Info(foreign).Reason));
        Assert.Equal((unknown.StatusCode, unknown.Status.Detail, Rpc.Info(unknown).Reason), (foreign.StatusCode, foreign.Status.Detail, Rpc.Info(foreign).Reason));
    }

    /// <summary>HLD-ADR-025 S3: the merged load depends only on the key (the order's), so a non-owner leading a load must not hand the owner its NOT_FOUND.</summary>
    [Fact]
    public async Task Concurrent_get_order_of_non_owner_and_owner_each_get_their_answer()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        AsyncUnaryCall<ApiOrder> foreign, owner;
        await using (var locker = t.NewDb())
        {
            await using var tx = await locker.Database.BeginTransactionAsync(Ct);
            try
            {
                await locker.Database.ExecuteSqlAsync($"LOCK TABLE orders IN ACCESS EXCLUSIVE MODE", Ct);
                foreign = CustomerOrder(t, Guid.NewGuid(), orderId); // leads the merged load and waits on the lock
                await using var probe = t.NewDb();
                await Poll.UntilAsync(async () => await probe.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync(Ct) >= 1, 10, "the non-owner's load waiting on orders");
                owner = CustomerOrder(t, account, orderId); // joins as a waiter
                await Task.Delay(500, Ct);
            }
            finally { await tx.CommitAsync(CancellationToken.None); } // always release, so a failed assertion cannot hang the module
        }

        Assert.Equal(orderId.ToString("D"), (await owner).Id);
        await Rpc.FailsAsync(foreign, "NOT_FOUND");
    }

    [Fact]
    public async Task Creating_order_is_not_cached_for_customer()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await CartAsync(t, account, (Device(t.Upstreams, 1000), 1, null));
        var seen = 0;
        t.Upstreams.Before = async method =>
        {
            if (method != "ReserveStock") return;
            await using var db = t.NewDb();
            var creating = await db.Orders.AsNoTracking().SingleAsync(o => o.AccountId == account, Ct); // the claim is committed, the placement is not
            Assert.Equal(OrderStatuses.Creating, creating.Status);
            await Rpc.FailsAsync(CustomerOrder(t, account, creating.Id), "NOT_FOUND");
            await AssertGoneAsync(t, CacheKeys.CustomerOrder(creating.Id));
            seen++;
        };

        var orderId = Guid.Parse((await CheckoutAsync(t, account)).OrderId);

        Assert.Equal(1, seen);
        Assert.Equal(OrderStatuses.PendingPayment, (await CustomerOrder(t, account, orderId)).Status);
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId));
    }

    [Fact]
    public async Task List_my_orders_caches_one_field_per_normalized_size()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        using var metrics = new MetricCapture(t.Services);
        var key = CacheKeys.Orders(account);

        var first = await List(t, account);
        var same = await List(t, account, pageSize: 50); // size 0 is 50: one field
        await List(t, account, pageSize: 10);

        Assert.Equal(orderId.ToString("D"), Assert.Single(first.Items).Id);
        Assert.Equal(first, same);
        await t.CacheSettledAsync(); // a miss stores fire-and-forget
        Assert.Equal(2, await t.Redis.HashLengthAsync(key));
        Assert.Equal(2, metrics.Count("order_read_seconds", ("endpoint", "list_my_orders"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "list_my_orders"), ("cache", "hit")));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(key))!.Value, TimeSpan.Zero, ReadCache.PerUser);
    }

    [Fact]
    public async Task Status_change_drops_order_and_list()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PaidAsync(t);
        Assert.Equal("paid", (await CustomerOrder(t, account, orderId)).Status);
        Assert.Equal("paid", Assert.Single((await List(t, account)).Items).Status);
        await StaffOrder(t, orderId);
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId), CacheKeys.StaffOrder(orderId), CacheKeys.Orders(account));

        await Consume.Async<ShipmentShippedConsumer>(t, FulfillmentMessages.ShipmentShipped, new ShipmentShippedV1(orderId, orderId, [], "TRACK-1"));

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId), CacheKeys.StaffOrder(orderId), CacheKeys.Orders(account));
        Assert.Equal("shipped", (await CustomerOrder(t, account, orderId)).Status);
        Assert.Equal("shipped", Assert.Single((await List(t, account)).Items).Status);
        Assert.Equal("shipped", (await StaffOrder(t, orderId)).Status);
    }

    [Fact]
    public async Task Placement_drops_what_was_cached_while_creating()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var account = Guid.NewGuid();
        await CartAsync(t, account, (Device(t.Upstreams, 1000), 1, null));
        Guid creatingId = default;
        t.Upstreams.Before = async method =>
        {
            if (method != "ReserveStock") return;
            await using var db = t.NewDb();
            creatingId = (await db.Orders.AsNoTracking().SingleAsync(o => o.AccountId == account, Ct)).Id;
            Assert.Equal("creating", (await StaffOrder(t, creatingId)).Status); // staff see it, so the staff view is cached while creating
            await AssertCachedAsync(t, CacheKeys.StaffOrder(creatingId));
        };

        await CheckoutAsync(t, account);

        await AssertGoneAsync(t, CacheKeys.StaffOrder(creatingId));
        Assert.Equal("pending_payment", (await StaffOrder(t, creatingId)).Status);
    }

    [Fact]
    public async Task Refund_completed_drops_order()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PaidAsync(t);
        Assert.Equal(0, (await CustomerOrder(t, account, orderId)).Lines[0].RefundedCents);
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId));

        await Consume.Async<RefundCompletedConsumer>(t, PaymentMessages.RefundCompleted, new RefundCompletedV1(orderId, Guid.NewGuid(), 500, [new RefundLineV1(1, 500)]));

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId));
        Assert.Equal(500, (await CustomerOrder(t, account, orderId)).Lines[0].RefundedCents);
    }

    [Fact]
    public async Task Return_events_drop_order()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PaidAsync(t);
        var returnId = Guid.NewGuid();
        var version = (await CustomerOrder(t, account, orderId)).Version;

        await Consume.Async<ReturnRequestedConsumer>(t, FulfillmentMessages.ReturnRequested, new ReturnRequestedV1(orderId, returnId));

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId));
        Assert.Equal(version + 1, (await CustomerOrder(t, account, orderId)).Version);

        await Consume.Async<ReturnClosedConsumer>(t, FulfillmentMessages.ReturnClosed, new ReturnClosedV1(orderId, returnId, "decided"));

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId));
        Assert.Equal(version + 2, (await CustomerOrder(t, account, orderId)).Version);

        await Consume.Async<ReturnClosedConsumer>(t, FulfillmentMessages.ReturnClosed, new ReturnClosedV1(orderId, returnId, "decided")); // a repeat changes nothing
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId));
    }

    [Fact]
    public async Task Return_decided_drops_order_with_returned_quantity()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PaidAsync(t);
        await Consume.Async<ShipmentDeliveredConsumer>(t, FulfillmentMessages.ShipmentDelivered, new ShipmentDeliveredV1(orderId, orderId, t.Clock.GetUtcNow()));
        Assert.Equal(0, (await CustomerOrder(t, account, orderId)).Lines[0].ReturnedQty);
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId));

        await Consume.Async<ReturnDecidedConsumer>(t, FulfillmentMessages.ReturnDecided, new ReturnDecidedV1(orderId, Guid.NewGuid(), [new AcceptedLineV1(1, 1)], 0));

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId));
        var order = await CustomerOrder(t, account, orderId);
        Assert.Equal((1, "partially_returned"), (order.Lines[0].ReturnedQty, order.Status));
    }

    [Fact]
    public async Task Stock_allocated_and_launch_release_drop_order()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var launchId = Guid.NewGuid();
        var orderId = Guid.Parse((await LaunchCheckoutAsync(t, Guid.NewGuid(), launchId, 1)).OrderId);
        await SucceededAsync(t, orderId); // awaiting_stock
        var version = (await StaffOrder(t, orderId)).Version;
        await AssertCachedAsync(t, CacheKeys.StaffOrder(orderId));

        await Consume.Async<StockAllocatedConsumer>(t, Bloom.Inventory.Contracts.InventoryMessages.StockAllocated, new Bloom.Inventory.Contracts.StockAllocatedV1(orderId));

        await AssertGoneAsync(t, CacheKeys.StaffOrder(orderId));
        Assert.Equal(version + 1, (await StaffOrder(t, orderId)).Version);
        await AssertCachedAsync(t, CacheKeys.StaffOrder(orderId));

        var otherId = Guid.Parse((await LaunchCheckoutAsync(t, Guid.NewGuid(), launchId, 1)).OrderId);
        await SucceededAsync(t, otherId); // awaiting_stock, no stock yet: the release only sets launch_released
        var otherVersion = (await StaffOrder(t, otherId)).Version;
        await AssertCachedAsync(t, CacheKeys.StaffOrder(otherId));

        await Consume.Async<LaunchStageChangedConsumer>(t, Bloom.Launch.Contracts.LaunchMessages.StageChanged,
            new Bloom.Launch.Contracts.LaunchStageChangedV1(launchId, "released", t.Clock.GetUtcNow(), t.Clock.GetUtcNow(), [], []));

        await AssertGoneAsync(t, CacheKeys.StaffOrder(otherId));
        Assert.Equal(otherVersion + 1, (await StaffOrder(t, otherId)).Version);
    }

    [Fact]
    public async Task Expiry_sweep_drops_order_and_list()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        Assert.Equal("pending_payment", (await CustomerOrder(t, account, orderId)).Status);
        Assert.Equal("pending_payment", Assert.Single((await List(t, account)).Items).Status);
        await AssertCachedAsync(t, CacheKeys.CustomerOrder(orderId), CacheKeys.Orders(account));
        await AgeDeadlinesAsync(t, TimeSpan.FromMinutes(16));

        Assert.Equal(1, await t.Sweeps().RunExpiryAsync(Ct));
        await t.CacheSettledAsync();

        await AssertGoneAsync(t, CacheKeys.CustomerOrder(orderId), CacheKeys.Orders(account));
        Assert.Equal("cancelled", (await CustomerOrder(t, account, orderId)).Status);
        Assert.Equal("cancelled", Assert.Single((await List(t, account)).Items).Status);
    }

    [Fact]
    public async Task Account_deleted_masks_ship_to_in_cached_staff_view()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var (account, orderId) = await PlacedAsync(t);
        Assert.Equal("Ada Lovelace", (await StaffOrder(t, orderId)).ShipTo.Name);
        Assert.Single(Lines(await (await GetCartAsync(t, TestCaller.Customer(account))).OkJsonAsync()));
        await AssertCachedAsync(t, CacheKeys.StaffOrder(orderId), CacheKeys.Cart(account));

        await Consume.Async<AccountDeletedConsumer>(t, IdentityMessages.AccountDeleted, new AccountDeletedV1(account));

        await AssertGoneAsync(t, CacheKeys.StaffOrder(orderId), CacheKeys.Cart(account));
        Assert.Equal("[deleted]", (await StaffOrder(t, orderId)).ShipTo.Name);
        Assert.Empty(Lines(await (await GetCartAsync(t, TestCaller.Customer(account))).OkJsonAsync()));
    }

    [Fact]
    public async Task Checkout_settings_cached_and_dropped_by_set_express_fee()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var admin = TestCaller.Staff("admin");
        using var metrics = new MetricCapture(t.Services);

        var first = await t.Rpc.Staff.GetCheckoutSettingsAsync(new GetCheckoutSettingsRequest(), admin.Call());
        await t.Rpc.Staff.GetCheckoutSettingsAsync(new GetCheckoutSettingsRequest(), admin.Call());

        Assert.Equal(1500, first.ExpressFeeCents);
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_checkout_settings"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("order_read_seconds", ("endpoint", "get_checkout_settings"), ("cache", "hit")));
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.CheckoutSettings))!.Value, ReadCache.PerUser, ReadCache.Shared);

        await t.Rpc.Staff.SetExpressFeeAsync(new SetExpressFeeRequest { ExpressFeeCents = 2000, Version = 0 }, admin.Call());
        await t.CacheSettledAsync();

        await AssertGoneAsync(t, CacheKeys.CheckoutSettings);
        Assert.Equal(2000, (await t.Rpc.Staff.GetCheckoutSettingsAsync(new GetCheckoutSettingsRequest(), admin.Call())).ExpressFeeCents);
    }

    [Fact]
    public async Task Checkout_reads_the_express_fee_live()
    {
        await using var t = await TestOrder.StartAsync(containers);
        var admin = TestCaller.Staff("admin");
        await t.Rpc.Staff.GetCheckoutSettingsAsync(new GetCheckoutSettingsRequest(), admin.Call()); // cached at 1500
        await using (var db = t.NewDb())
            await db.Database.ExecuteSqlAsync($"UPDATE checkout_settings SET express_fee_cents = 2500", Ct); // a direct write: the cache does not know
        var account = Guid.NewGuid();
        await CartAsync(t, account, (Device(t.Upstreams, 1000), 1, null));

        var started = await CheckoutAsync(t, account, configure: r => r.ShippingOption = "express");

        Assert.Equal(2500, started.ShippingCents);
    }

    [Fact]
    public async Task Redis_down_reads_and_checkout_still_work()
    {
        await using var t = await TestOrder.StartAsync(containers, o => o.Config["Order:Redis"] = "127.0.0.1:1,connectTimeout=200");
        var (account, orderId) = await PlacedAsync(t); // the placement's delete is dropped, the checkout succeeds
        var caller = TestCaller.Customer(account);

        Assert.Single(Lines(await (await GetCartAsync(t, caller)).OkJsonAsync()));
        Assert.Equal(orderId.ToString("D"), (await CustomerOrder(t, account, orderId)).Id);
        Assert.Equal(orderId.ToString("D"), (await StaffOrder(t, orderId)).Id);
        Assert.Single((await List(t, account)).Items);
        Assert.Equal(1500, (await t.Rpc.Staff.GetCheckoutSettingsAsync(new GetCheckoutSettingsRequest(), TestCaller.Staff("admin").Call())).ExpressFeeCents);

        var other = Device(t.Upstreams, 2000);
        using var upsert = await t.SendAsync(HttpMethod.Put, "/api/cart/lines", new { kind = other.Kind, skuId = other.SkuId, quantity = 1, version = 1 }, caller);
        Assert.Equal(2, Lines(await upsert.OkJsonAsync()).Length);
    }
}
