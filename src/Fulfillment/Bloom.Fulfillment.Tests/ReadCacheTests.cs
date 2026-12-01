using System.Text.Json;
using Bloom.Fulfillment.Caching;
using Bloom.Fulfillment.Consumers;
using Bloom.Fulfillment.Data;
using Bloom.Fulfillment.Worker;
using Bloom.Identity.Contracts;
using Bloom.Order.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bloom.Fulfillment.Tests;

/// <summary>Cache-aside of the returns, coverage and staff list views and the writers that drop them.</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TestCaller Warehouse = TestCaller.Staff("warehouse");
    private static readonly TestCaller Support = TestCaller.Staff("support");
    private const string Admin = "/api/admin/fulfillment";

    private static async Task<(OrderReadyToFulfillV1 Order, string[] Serials, TestCaller Customer)> DeliveredAsync(TestFulfillment t)
    {
        var id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);
        string[] serials = [$"RCB{id}", $"RCA{id}"];
        await Seed.DeliveredAsync(t, ready, serials);
        return (ready, serials, TestCaller.Customer(ready.AccountId));
    }

    private static async Task<JsonElement> GetAsync(TestFulfillment t, string path, TestCaller caller)
    {
        using var response = await t.SendAsync(HttpMethod.Get, path, null, caller);
        return await response.OkJsonAsync();
    }

    private static async Task<string> CoverageStatusAsync(TestFulfillment t, string serial, TestCaller caller) =>
        (await GetAsync(t, caller.Type == "staff" ? $"{Admin}/warranty/{serial}" : $"/api/warranty/{serial}", caller)).GetProperty("status").GetString()!;

    private static Task<bool> ExistsAsync(TestFulfillment t, string key) => t.Redis.KeyExistsAsync(key);

    private static async Task<(OrderReadyToFulfillV1 Order, Guid ShipmentId, string Tracking)> HandedOverAsync(TestFulfillment t)
    {
        var id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);
        var (_, shipmentId) = await Seed.LabelReadyAsync(t, ready, $"RCB{id}", $"RCA{id}");
        using (var response = await t.SendAsync(HttpMethod.Post, $"{Admin}/handover", new { shipmentId }, Warehouse)) await response.OkJsonAsync();
        return (ready, shipmentId, (await Seed.ShipmentAsync(t, shipmentId)).TrackingNumber!);
    }

    [Fact]
    public async Task List_my_returns_hit_then_miss_and_dropped_by_label_worker()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (order, _, customer) = await DeliveredAsync(t);
        var key = CacheKeys.MyReturns(customer.Id);
        using var metrics = new MetricCapture(t.Services);

        Assert.Empty((await GetAsync(t, "/api/returns", customer)).GetProperty("items").EnumerateArray());
        Assert.True(await ExistsAsync(t, key));
        await GetAsync(t, "/api/returns", customer);
        Assert.Equal(1, metrics.Count("fulfillment_read_seconds", ("endpoint", "list_my_returns"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("fulfillment_read_seconds", ("endpoint", "list_my_returns"), ("cache", "hit")));

        var returnId = await Seed.ReturnAsync(t, order.OrderId, customer, (1, 1)); // RequestReturn drops the cached empty page
        Assert.False(await ExistsAsync(t, key));
        var requested = (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0];
        Assert.Equal(("requested", ""), (requested.GetProperty("status").GetString(), requested.TryGetProperty("labelUrl", out var none) ? none.GetString() : ""));
        Assert.True(await ExistsAsync(t, key));

        await Seed.RunLabelWorkerAsync(t);

        Assert.False(await ExistsAsync(t, key));
        var issued = (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0];
        Assert.Equal((returnId.ToString(), "label_issued"), (issued.GetProperty("id").GetString(), issued.GetProperty("status").GetString()));
        Assert.NotEmpty(issued.GetProperty("labelUrl").GetString()!);
    }

    [Fact]
    public async Task Staff_lists_dropped_by_their_writers()
    {
        await using var t = await TestFulfillment.StartAsync(containers);

        // ListPackTasks: dropped by the ready-to-fulfill consumer, then by start packing
        await GetAsync(t, $"{Admin}/tasks", Warehouse);
        Assert.True(await ExistsAsync(t, CacheKeys.PackTasks));
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);
        Assert.False(await ExistsAsync(t, CacheKeys.PackTasks));
        var tasks = (await GetAsync(t, $"{Admin}/tasks", Warehouse)).GetProperty("items");
        Assert.Equal("pending", tasks[0].GetProperty("status").GetString());
        var task = (await Seed.TaskAsync(t, ready.OrderId))!;
        using (var start = await t.SendAsync(HttpMethod.Post, $"{Admin}/tasks/{task.Id}/start", new { version = task.Version }, Warehouse)) await start.OkJsonAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.PackTasks));
        Assert.Equal("packing", (await GetAsync(t, $"{Admin}/tasks", Warehouse)).GetProperty("items")[0].GetProperty("status").GetString());

        // ListReturns: dropped by receive
        var (order, _, customer) = await DeliveredAsync(t);
        var returnId = await Seed.ReturnAsync(t, order.OrderId, customer, (1, 1));
        await Seed.RunLabelWorkerAsync(t);
        Assert.Equal("label_issued", (await GetAsync(t, $"{Admin}/returns", Warehouse)).GetProperty("items")[0].GetProperty("status").GetString());
        Assert.True(await ExistsAsync(t, CacheKeys.Returns));
        using (var receive = await t.SendAsync(HttpMethod.Post, $"{Admin}/returns/{returnId}/receive", new { }, Warehouse)) await receive.OkJsonAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.Returns));
        Assert.Equal("received", (await GetAsync(t, $"{Admin}/returns", Warehouse)).GetProperty("items")[0].GetProperty("status").GetString());

        // ListDeliveryFailures: dropped by the possibly-lost sweep, then by dismiss
        var (_, shipmentId, tracking) = await HandedOverAsync(t);
        await Seed.TrackAsync(t, tracking, "TRANSIT");
        Assert.Empty((await GetAsync(t, $"{Admin}/failures", Support)).GetProperty("items").EnumerateArray());
        Assert.True(await ExistsAsync(t, CacheKeys.DeliveryFailures));
        await t.AgeAsync(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        await ActivatorUtilities.CreateInstance<Sweeps>(t.Services).RunPossiblyLostAsync(Ct);
        await t.CacheSettledAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.DeliveryFailures));
        Assert.Equal("possibly_lost", (await GetAsync(t, $"{Admin}/failures", Support)).GetProperty("items")[0].GetProperty("status").GetString());
        using (var dismiss = await t.SendAsync(HttpMethod.Post, $"{Admin}/shipments/{shipmentId}/dismiss", new { }, Support)) await dismiss.OkJsonAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.DeliveryFailures));
        Assert.Equal("dismissed", (await GetAsync(t, $"{Admin}/failures", Support)).GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Coverage_cached_for_owner_is_not_found_for_another_customer()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (_, serials, owner) = await DeliveredAsync(t);

        Assert.Equal("active", await CoverageStatusAsync(t, serials[0], owner));
        Assert.True(await ExistsAsync(t, CacheKeys.CustomerCoverage(serials[0])));

        var other = TestCaller.Customer();
        using var stranger = await t.SendAsync(HttpMethod.Get, $"/api/warranty/{serials[0]}", null, other);
        var strangerBody = await stranger.Content.ReadAsStringAsync(Ct);
        await stranger.ExpectErrorAsync(404, "NOT_FOUND");
        using var unknown = await t.SendAsync(HttpMethod.Get, "/api/warranty/NOSUCHSERIAL1", null, other);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(Ct), strangerBody); // the same NOT_FOUND ("The coverage") as an unknown serial
        Assert.Equal("active", await CoverageStatusAsync(t, serials[0], owner)); // the owner still reads it
    }

    [Fact]
    public async Task Active_coverage_entry_expires_by_ends_at()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (_, serials, _) = await DeliveredAsync(t);
        await using (var db = t.NewDb())
            await db.Database.ExecuteSqlAsync(
                $"UPDATE warranty_coverages SET ends_at = now() + interval '3 seconds' WHERE serial = {serials[0]}", Ct);

        Assert.Equal("active", await CoverageStatusAsync(t, serials[0], Support));

        var ttl = await t.Redis.KeyTimeToLiveAsync(CacheKeys.StaffCoverage(serials[0]));
        Assert.NotNull(ttl);
        Assert.InRange(ttl!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await Task.Delay(TimeSpan.FromSeconds(3.5), Ct);
        Assert.Equal("expired", await CoverageStatusAsync(t, serials[0], Support));
    }

    [Fact]
    public async Task Coverage_dropped_by_delivery_and_refund_cancel()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);
        string[] serials = [$"RCB{id}", $"RCA{id}"];
        var (_, shipmentId) = await Seed.LabelReadyAsync(t, ready, serials);
        var customer = TestCaller.Customer(ready.AccountId);
        var covered = (await Seed.CoveragesAsync(t, ready.OrderId)).Single().Serial;

        Assert.Equal("pending_delivery", await CoverageStatusAsync(t, covered, customer));
        Assert.Equal("pending_delivery", await CoverageStatusAsync(t, covered, Support));

        using (var handover = await t.SendAsync(HttpMethod.Post, $"{Admin}/handover", new { shipmentId }, Warehouse)) await handover.OkJsonAsync();
        await Seed.TrackAsync(t, (await Seed.ShipmentAsync(t, shipmentId)).TrackingNumber!, "DELIVERED");
        Assert.Equal("active", await CoverageStatusAsync(t, covered, customer));
        Assert.Equal("active", await CoverageStatusAsync(t, covered, Support));

        await Seed.ReturnAsync(t, ready.OrderId, customer, (2, 1)); // plan-only: refunded at once, the coverage ends
        Assert.Equal("cancelled", await CoverageStatusAsync(t, covered, customer));
        Assert.Equal("cancelled", await CoverageStatusAsync(t, covered, Support));
    }

    /// <summary>Fills the customer's and the staff list of returns.</summary>
    private static async Task PrimeReturnsAsync(TestFulfillment t, TestCaller customer)
    {
        await GetAsync(t, "/api/returns", customer);
        await GetAsync(t, $"{Admin}/returns", Warehouse);
        Assert.True(await ExistsAsync(t, CacheKeys.MyReturns(customer.Id)) && await ExistsAsync(t, CacheKeys.Returns));
    }

    private static async Task AssertReturnsDroppedAsync(TestFulfillment t, TestCaller customer, string by)
    {
        await t.CacheSettledAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.MyReturns(customer.Id)) || await ExistsAsync(t, CacheKeys.Returns), by);
    }

    [Fact]
    public async Task Return_writers_drop_both_lists()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (order, serials, customer) = await DeliveredAsync(t);
        var returnId = await Seed.ReturnAsync(t, order.OrderId, customer, (1, 1));
        await Seed.RunLabelWorkerAsync(t);
        var tracking = (await Seed.ShipmentAsync(t, (await Seed.ReturnRequestAsync(t, returnId)).ReturnShipmentId!.Value)).TrackingNumber!;

        await PrimeReturnsAsync(t, customer);
        await Seed.TrackAsync(t, tracking, "TRANSIT");
        await AssertReturnsDroppedAsync(t, customer, "carrier scan");
        Assert.Equal("in_transit", (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0].GetProperty("status").GetString());

        using (var receive = await t.SendAsync(HttpMethod.Post, $"{Admin}/returns/{returnId}/receive", new { }, Warehouse)) await receive.OkJsonAsync();
        await PrimeReturnsAsync(t, customer);
        var units = new[] { new { unitNo = 1, receivedSerial = serials[0], result = "ok", notes = "" } };
        using (var inspect = await t.SendAsync(HttpMethod.Post, $"{Admin}/returns/{returnId}/inspection", new { units }, Warehouse)) await inspect.OkJsonAsync();
        await AssertReturnsDroppedAsync(t, customer, "inspection");
        Assert.Equal("ok", (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0].GetProperty("units")[0].GetProperty("inspectionResult").GetString());

        await PrimeReturnsAsync(t, customer);
        using (var decide = await t.SendAsync(HttpMethod.Post, $"{Admin}/returns/{returnId}/decision",
            new { units = new[] { new { unitNo = 1, decision = "full", partialCents = 0 } } }, Support, Guid.NewGuid())) await decide.OkJsonAsync();
        await AssertReturnsDroppedAsync(t, customer, "decision");
        Assert.Equal("decided", (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0].GetProperty("status").GetString());

        // the expiry sweep, then an account deletion, each on a return that is still open
        var late = await Seed.ReturnAsync(t, order.OrderId, customer, (1, 1));
        await PrimeReturnsAsync(t, customer);
        await t.AgeAsync(TimeSpan.FromDays(15));
        await ActivatorUtilities.CreateInstance<Sweeps>(t.Services).RunReturnExpiryAsync(Ct);
        await AssertReturnsDroppedAsync(t, customer, "expiry sweep");
        Assert.Equal("expired", (await Seed.ReturnRequestAsync(t, late)).Status);

        Assert.Equal("expired", (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Account_deletion_drops_the_returns_it_expires()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (order, _, customer) = await DeliveredAsync(t);
        await Seed.ReturnAsync(t, order.OrderId, customer, (1, 1));
        await PrimeReturnsAsync(t, customer);

        await Consume.Async<AccountDeletedConsumer>(t, IdentityMessages.AccountDeleted, new AccountDeletedV1(customer.Id));

        await AssertReturnsDroppedAsync(t, customer, "account deletion");
        Assert.Equal("expired", (await GetAsync(t, "/api/returns", customer)).GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Pack_task_writers_drop_the_list()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);
        var task = (await Seed.TaskAsync(t, ready.OrderId))!;
        var path = $"{Admin}/tasks/{task.Id}";

        async Task StepAsync(string by, string route, object body)
        {
            await GetAsync(t, $"{Admin}/tasks", Warehouse);
            Assert.True(await ExistsAsync(t, CacheKeys.PackTasks), by);
            using var response = await t.SendAsync(HttpMethod.Post, $"{path}{route}", body, Warehouse);
            await response.OkJsonAsync();
            Assert.False(await ExistsAsync(t, CacheKeys.PackTasks), by);
        }

        await StepAsync("start", "/start", new { version = task.Version });
        await StepAsync("scan", "/serials", new { lineNo = 1, serial = "RCP1" });
        await StepAsync("replace", "/serials/replace", new { oldSerial = "RCP1", newSerial = "RCP2" });
        await StepAsync("unassign", "/serials/unassign", new { serial = "RCP2" });
        await StepAsync("scan again", "/serials", new { lineNo = 1, serial = "RCP1" });
        await StepAsync("scan second", "/serials", new { lineNo = 1, serial = "RCP2" });
        await StepAsync("complete", "/complete", new { version = task.Version + 1 });
        await using var db = t.NewDb();
        var shipmentId = await db.Shipments.AsNoTracking().Where(s => s.PackTaskId == task.Id).Select(s => s.Id).SingleAsync(Ct);
        await Seed.RunLabelWorkerAsync(t);

        await GetAsync(t, $"{Admin}/tasks", Warehouse);
        using (var handover = await t.SendAsync(HttpMethod.Post, $"{Admin}/handover", new { shipmentId }, Warehouse)) await handover.OkJsonAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.PackTasks), "handover");
        Assert.Equal("handed_over", (await GetAsync(t, $"{Admin}/tasks", Warehouse)).GetProperty("items")[0].GetProperty("status").GetString());

        // a Support cancel of another order's pending task
        var other = Seed.Ready();
        await Seed.ReadyAsync(t, other);
        await GetAsync(t, $"{Admin}/tasks", Warehouse);
        await t.Internal.CancelPackTaskAsync(new() { OrderId = other.OrderId.ToString("D"), By = "support" }, cancellationToken: Ct).ResponseAsync;
        await t.CacheSettledAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.PackTasks), "cancel");
    }

    [Fact]
    public async Task Failure_writers_drop_failures_and_coverage()
    {
        await using var t = await TestFulfillment.StartAsync(containers);
        var (order, shipmentId, tracking) = await HandedOverAsync(t);
        var customer = TestCaller.Customer(order.AccountId);
        var covered = (await Seed.CoveragesAsync(t, order.OrderId)).Single().Serial;
        Assert.Equal("pending_delivery", await CoverageStatusAsync(t, covered, Support));
        await GetAsync(t, $"{Admin}/failures", Support);

        await Seed.TrackAsync(t, tracking, "FAILURE"); // the webhook flags it
        Assert.False(await ExistsAsync(t, CacheKeys.DeliveryFailures), "flag");
        Assert.Equal("possibly_lost", (await GetAsync(t, $"{Admin}/failures", Support)).GetProperty("items")[0].GetProperty("status").GetString());

        using (var lost = await t.SendAsync(HttpMethod.Post, $"{Admin}/shipments/{shipmentId}/lost", new { resolution = "refund" }, Support, Guid.NewGuid())) await lost.OkJsonAsync();
        Assert.False(await ExistsAsync(t, CacheKeys.DeliveryFailures), "refund");
        Assert.Equal("resolved_refund", (await GetAsync(t, $"{Admin}/failures", Support)).GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal("cancelled", await CoverageStatusAsync(t, covered, Support));
        Assert.Equal("cancelled", await CoverageStatusAsync(t, covered, customer));
    }

    [Fact]
    public async Task Redis_down_reads_and_packing_still_work()
    {
        await using var t = await TestFulfillment.StartAsync(containers, o => o.Config["Fulfillment:Redis"] = "127.0.0.1:1,connectTimeout=200");
        var ready = Seed.Ready();
        await Seed.ReadyAsync(t, ready);

        Assert.Single((await GetAsync(t, $"{Admin}/tasks", Warehouse)).GetProperty("items").EnumerateArray());
        await Seed.PackedAsync(t, ready, "RCDOWN1", "RCDOWN2");
        Assert.Equal("packed", (await GetAsync(t, $"{Admin}/tasks", Warehouse)).GetProperty("items")[0].GetProperty("status").GetString());
    }
}
