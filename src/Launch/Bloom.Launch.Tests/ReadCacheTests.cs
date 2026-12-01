using Bloom.Launch.Data;
using Bloom.Launch.WaitingRoom;
using Bloom.Shared.Caching;
using Google.Protobuf.WellKnownTypes;
using StackExchange.Redis;

namespace Bloom.Launch.Tests;

/// <summary>Cache-aside of <c>AdminListLaunches</c> and the <c>launches</c> writers that drop it (plan Task 4).</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<TestLaunch> StartAsync(Action<TestLaunchOptions>? configure = null) => TestLaunch.StartAsync(containers, configure);

    private static Task<AdminListLaunchesResponse> ListAsync(TestLaunch t, int pageSize = 0) =>
        t.Admin.AdminListLaunchesAsync(new() { PageSize = pageSize }, Api.Staff(), cancellationToken: Ct).ResponseAsync;

    /// <summary>Plants a field so a test sees the hash dropped, whatever a list call would have put there.</summary>
    private static Task PlantAsync(TestLaunch t) => t.Redis.HashSetAsync(RedisKeys.AdminLaunches, "planted", "x");

    private static async Task AssertDroppedAsync(TestLaunch t) => Assert.False(await t.Redis.KeyExistsAsync(RedisKeys.AdminLaunches), "admin:launches should have been dropped");

    private static Timestamp In(TimeSpan span) => Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.Add(span));

    [Fact]
    public async Task Admin_list_launches_hit_then_miss_metrics()
    {
        await using var t = await StartAsync();
        await Seed.LaunchAsync(t, LaunchStages.Draft);
        using var metrics = new MetricCapture(t.Services);

        var first = await ListAsync(t);
        var second = await ListAsync(t);

        Assert.Single(first.Launches);
        Assert.Equal(first, second);
        Assert.Equal(1, metrics.Count("launch_read_seconds", ("endpoint", "admin_list_launches"), ("cache", "miss")));
        Assert.Equal(1, metrics.Count("launch_read_seconds", ("endpoint", "admin_list_launches"), ("cache", "hit")));
        var ttl = (await t.Redis.KeyTimeToLiveAsync(RedisKeys.AdminLaunches))!.Value;
        Assert.InRange(ttl, TimeSpan.FromSeconds(60), ReadCache.Shared);
    }

    [Fact]
    public async Task Admin_list_launches_default_page_size_shares_the_entry_of_size_20()
    {
        await using var t = await StartAsync();
        await Seed.LaunchAsync(t, LaunchStages.Draft);
        using var metrics = new MetricCapture(t.Services);

        await ListAsync(t);
        await ListAsync(t, 20);

        Assert.Equal(1, metrics.Count("launch_read_seconds", ("endpoint", "admin_list_launches"), ("cache", "hit")));
    }

    [Fact]
    public async Task Create_launch_drops_admin_list()
    {
        await using var t = await StartAsync();
        await Seed.LaunchAsync(t, LaunchStages.Draft);
        Assert.Single((await ListAsync(t)).Launches);

        var created = await t.Admin.CreateLaunchAsync(new() { Name = "New", LaunchTime = In(TimeSpan.FromDays(1)), ReleaseDate = In(TimeSpan.FromDays(2)), AdmissionRate = 5 },
            Api.Staff(), cancellationToken: Ct).ResponseAsync;

        var list = await ListAsync(t);
        Assert.Equal(2, list.Launches.Count);
        Assert.Contains(list.Launches, l => l.Id == created.Id);
    }

    [Fact]
    public async Task Edit_and_scheduler_drop_admin_list()
    {
        await using var t = await StartAsync();
        var edited = await Seed.LaunchAsync(t, LaunchStages.Draft);
        var due = await Seed.LaunchAsync(t, LaunchStages.Announced);
        await t.SqlAsync($"UPDATE launches SET launch_time = now() - interval '1 second' WHERE id = {due.Id}");

        await ListAsync(t);
        await t.CacheSettledAsync(); // a miss stores fire-and-forget
        Assert.True(await t.Redis.KeyExistsAsync(RedisKeys.AdminLaunches));
        await t.Admin.SetLaunchTimeAsync(new() { LaunchId = edited.Id.ToString(), LaunchTime = In(TimeSpan.FromHours(3)), Version = 0 }, Api.Staff(), cancellationToken: Ct).ResponseAsync;
        await AssertDroppedAsync(t);

        await ListAsync(t);
        await t.CacheSettledAsync(); // a miss stores fire-and-forget
        Assert.True(await t.Redis.KeyExistsAsync(RedisKeys.AdminLaunches));
        await t.RunSchedulerAsync();
        await AssertDroppedAsync(t);
        Assert.Contains((await ListAsync(t)).Launches, l => l.Id == due.Id.ToString() && l.Stage == LaunchStages.PreorderOpen);
    }

    [Fact]
    public async Task Product_sku_and_room_close_drop_admin_list()
    {
        await using var t = await StartAsync();
        var draft = await Seed.LaunchAsync(t, LaunchStages.Draft, products: new SeedProduct(2));
        var sku = Guid.NewGuid();
        t.Catalog.Sku(sku, draft.Products[0]);

        await PlantAsync(t);
        await t.Admin.AddLaunchProductAsync(new() { LaunchId = draft.Id.ToString(), ProductId = Guid.NewGuid().ToString(), PurchaseLimit = 3 }, Api.Staff(), cancellationToken: Ct).ResponseAsync;
        await AssertDroppedAsync(t);

        await PlantAsync(t);
        await t.Admin.AddLaunchSkuAsync(new() { LaunchId = draft.Id.ToString(), SkuId = sku.ToString(), ProductId = draft.Products[0].ToString(), Allocation = 5 }, Api.Staff(), cancellationToken: Ct).ResponseAsync;
        await AssertDroppedAsync(t);

        var soldOut = await Seed.LaunchAsync(t, products: new SeedProduct(2, 3));
        await t.SqlAsync($"UPDATE launch_skus SET sold = allocation WHERE launch_id = {soldOut.Id}");
        await PlantAsync(t);
        await t.TickAsync(soldOut.Id);
        await AssertDroppedAsync(t);
    }

    [Fact]
    public async Task Bad_page_token_is_rejected_before_the_cache()
    {
        await using var t = await StartAsync();

        await Rpc.FailsAsync(t.Admin.AdminListLaunchesAsync(new() { PageToken = "zz" }, Api.Staff(), cancellationToken: Ct), "VALIDATION_FAILED");

        Assert.False(await t.Redis.KeyExistsAsync(RedisKeys.AdminLaunches));
    }

    [Fact]
    public async Task Redis_down_admin_list_still_served()
    {
        await using var t = await StartAsync(o => o.Config["Launch:Redis"] = "127.0.0.1:1,connectTimeout=500");
        await Seed.LaunchAsync(t, LaunchStages.Draft);

        Assert.Single((await ListAsync(t)).Launches);
    }

    [Fact]
    public async Task A_failed_drop_does_not_fail_the_write()
    {
        await using var t = await StartAsync(o => o.Config["Launch:Redis"] = "127.0.0.1:1,connectTimeout=500");
        var launch = await Seed.LaunchAsync(t, LaunchStages.Draft);

        await t.Admin.SetLaunchTimeAsync(new() { LaunchId = launch.Id.ToString(), LaunchTime = In(TimeSpan.FromHours(3)), Version = 0 }, Api.Staff(), cancellationToken: Ct).ResponseAsync;

        Assert.Equal(1, (await t.RowAsync(launch.Id)).Version);
    }
}
