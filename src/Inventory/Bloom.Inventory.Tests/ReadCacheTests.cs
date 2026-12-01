using Bloom.Fulfillment.Contracts;
using Bloom.Inventory.Consumers;
using StackExchange.Redis;

namespace Bloom.Inventory.Tests;

/// <summary>Cache-aside of <c>GetSerial</c> and the writers of <c>serial_units</c> that drop it (a rollback keeps it).</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RedisKey Key(string serial) => $"serial:{serial}";

    private static async Task<string> StatusAsync(TestInventory t, string serial)
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"/api/admin/inventory/serials/{serial}", caller: TestCaller.Staff("warehouse"));
        return (await response.OkJsonAsync()).GetProperty("status").GetString()!;
    }

    private static Task<HttpResponseMessage> AdjustAsync(TestInventory t, Guid sku, int delta, string reason, string serial) =>
        t.SendAsync(HttpMethod.Post, "/api/admin/inventory/adjustments",
            new { skuId = sku, delta, reasonCode = reason, note = "counted", serial, newSerials = Array.Empty<string>(), newImeis = Array.Empty<string>() },
            TestCaller.Staff("warehouse"), Guid.NewGuid());

    /// <summary>A serialized SKU with ABC123, ABC124 and ABC125; two of them sold to a paid order, ABC123 and ABC124 assigned. Returns the SKU and the order.</summary>
    private static async Task<(Guid Sku, Guid OrderId)> SoldAsync(TestInventory t)
    {
        var sku = Seed.Sku(t, serialized: true);
        await Seed.ReceiveAsync(t, sku, 3, ["ABC123", "ABC124", "ABC125"]);
        var orderId = Guid.CreateVersion7();
        await Seed.ReserveAsync(t, orderId, (sku, 2));
        await Seed.PaidAsync(t, orderId, null, (sku, 2));
        foreach (var serial in new[] { "ABC123", "ABC124" })
            await t.Packing.AssignSerialAsync(new() { RefId = orderId.ToString(), SkuId = sku.ToString(), Serial = serial }, cancellationToken: Ct);
        await t.CacheSettledAsync();
        return (sku, orderId);
    }

    private static async Task CacheAsync(TestInventory t, params string[] serials)
    {
        foreach (var serial in serials)
        {
            await StatusAsync(t, serial);
            Assert.True(await t.Redis.KeyExistsAsync(Key(serial)), serial);
        }
    }

    private static async Task AssertDroppedAsync(TestInventory t, params string[] serials)
    {
        foreach (var serial in serials) Assert.False(await t.Redis.KeyExistsAsync(Key(serial)), serial);
    }

    [Fact]
    public async Task Get_serial_hit_then_miss_metrics()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var sku = Seed.Sku(t, serialized: true);
        await Seed.ReceiveAsync(t, sku, 1, ["ABC123"]);
        using var metrics = new MetricCapture(t.Services);

        Assert.Equal("in_stock", await StatusAsync(t, "%20abc123%20"));
        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC123")));
        Assert.Equal("in_stock", await StatusAsync(t, "ABC123"));

        Assert.Equal(1, metrics.Count("inventory_read_seconds", ("endpoint", "get_serial"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("inventory_read_seconds", ("endpoint", "get_serial"), ("cache", "hit")));
    }

    [Fact]
    public async Task Unknown_serial_is_not_cached()
    {
        await using var t = await TestInventory.StartAsync(containers);

        using var response = await t.SendAsync(HttpMethod.Get, "/api/admin/inventory/serials/NOPE1", caller: TestCaller.Staff("warehouse"));
        await response.ExpectErrorAsync(404, "NOT_FOUND");

        Assert.False(await t.Redis.KeyExistsAsync(Key("NOPE1")));
    }

    [Fact]
    public async Task Adjustment_and_packing_drop_serial()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (sku, orderId) = await SoldAsync(t);

        await CacheAsync(t, "ABC125");
        using (await AdjustAsync(t, sku, -1, "lost_in_warehouse", "abc125")) { }
        await AssertDroppedAsync(t, "ABC125");
        Assert.Equal("lost", await StatusAsync(t, "ABC125"));

        using (await AdjustAsync(t, sku, 1, "found", "ABC125")) { }
        await AssertDroppedAsync(t, "ABC125");
        Assert.Equal("in_stock", await StatusAsync(t, "ABC125"));

        await CacheAsync(t, "ABC123", "ABC124");
        await t.Packing.UnassignSerialAsync(new() { RefId = orderId.ToString(), Serial = "ABC123" }, cancellationToken: Ct);
        await t.CacheSettledAsync();
        await AssertDroppedAsync(t, "ABC123");
        Assert.Equal("in_stock", await StatusAsync(t, "ABC123"));

        await CacheAsync(t, "ABC123");
        await t.Packing.AssignSerialAsync(new() { RefId = orderId.ToString(), SkuId = sku.ToString(), Serial = "ABC123" }, cancellationToken: Ct);
        await t.CacheSettledAsync();
        await AssertDroppedAsync(t, "ABC123");
        Assert.Equal("assigned", await StatusAsync(t, "ABC123"));

        await CacheAsync(t, "ABC123", "ABC125");
        await t.Packing.ReplaceSerialAsync(new() { RefId = orderId.ToString(), OldSerial = "ABC123", NewSerial = "ABC125" }, cancellationToken: Ct);
        await t.CacheSettledAsync();
        await AssertDroppedAsync(t, "ABC123", "ABC125");
        Assert.Equal(("in_stock", "assigned"), (await StatusAsync(t, "ABC123"), await StatusAsync(t, "ABC125")));
    }

    [Fact]
    public async Task Shipped_consumer_drops_every_shipped_serial()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (sku, orderId) = await SoldAsync(t);
        await CacheAsync(t, "ABC123", "ABC124", "ABC125");

        await Seed.ShipAsync(t, orderId, orderId, (sku, 2));

        await AssertDroppedAsync(t, "ABC123", "ABC124");
        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC125")));
        Assert.Equal(("shipped", "shipped"), (await StatusAsync(t, "ABC123"), await StatusAsync(t, "ABC124")));
    }

    [Fact]
    public async Task Release_consumer_drops_every_released_serial()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (_, orderId) = await SoldAsync(t);
        await CacheAsync(t, "ABC123", "ABC124", "ABC125");

        await Seed.ReleaseAsync(t, orderId);

        await AssertDroppedAsync(t, "ABC123", "ABC124");
        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC125")));
        Assert.Equal(("in_stock", "in_stock"), (await StatusAsync(t, "ABC123"), await StatusAsync(t, "ABC124")));
    }

    [Fact]
    public async Task Fulfillment_commands_drop_their_serials()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (sku, orderId) = await SoldAsync(t);
        await Seed.ShipAsync(t, orderId, orderId, (sku, 2));
        await CacheAsync(t, "ABC123", "ABC124");

        await Consume.Async<CustomerReturnConsumer>(t, FulfillmentMessages.ReceiveCustomerReturn, new ReceiveCustomerReturnV1(orderId, [new(sku, "abc123", 1)]));
        await AssertDroppedAsync(t, "ABC123");
        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC124")));
        Assert.Equal("returned", await StatusAsync(t, "ABC123"));

        await Consume.Async<ReturnedToSenderConsumer>(t, FulfillmentMessages.ReceiveReturnedToSender, new ReceiveReturnedToSenderV1(orderId, [new(sku, "ABC124", 1, "sealed")]));
        await AssertDroppedAsync(t, "ABC124");
        Assert.Equal("in_stock", await StatusAsync(t, "ABC124"));
    }

    [Fact]
    public async Task Lost_in_transit_drops_every_lost_serial()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (sku, orderId) = await SoldAsync(t);
        await Seed.ShipAsync(t, orderId, orderId, (sku, 2));
        await CacheAsync(t, "ABC123", "ABC124");

        await Consume.Async<LostInTransitConsumer>(t, FulfillmentMessages.MarkLostInTransit, new MarkLostInTransitV1(orderId));

        await AssertDroppedAsync(t, "ABC123", "ABC124");
        Assert.Equal(("lost", "lost"), (await StatusAsync(t, "ABC123"), await StatusAsync(t, "ABC124")));
    }

    [Fact]
    public async Task Rolled_back_consumer_keeps_serial_cached()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var (sku, orderId) = await SoldAsync(t);
        await CacheAsync(t, "ABC123", "ABC124");

        await Consume.Async<ShipmentShippedConsumer>(t, FulfillmentMessages.ShipmentShipped,
            new ShipmentShippedV1(orderId, orderId, [new(sku, 2, [])], "TRK1"), commit: false);

        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC123")));
        Assert.True(await t.Redis.KeyExistsAsync(Key("ABC124")));
        Assert.Equal("assigned", (await Seed.SerialAsync(t, "ABC123")).Status);
    }

    [Fact]
    public async Task Redis_down_get_serial_still_served()
    {
        await using var t = await TestInventory.StartAsync(containers, o => o.Config["Inventory:Redis"] = "127.0.0.1:1,connectTimeout=200");
        var sku = Seed.Sku(t, serialized: true);
        await Seed.ReceiveAsync(t, sku, 1, ["ABC123"]);

        Assert.Equal("in_stock", await StatusAsync(t, "ABC123"));
        using (await AdjustAsync(t, sku, -1, "lost_in_warehouse", "ABC123")) { }
        Assert.Equal("lost", await StatusAsync(t, "ABC123"));
    }
}
