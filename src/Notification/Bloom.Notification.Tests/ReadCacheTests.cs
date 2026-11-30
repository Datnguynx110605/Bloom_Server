using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bloom.Identity.Contracts;
using Bloom.Notification.Caching;
using Bloom.Order.Contracts;
using Bloom.Shared.Caching;
using Testcontainers.Redis;

namespace Bloom.Notification.Tests;

/// <summary>Cache-aside of <c>ListNotifications</c> and <c>GetUnreadCount</c>, and the writers that drop them.</summary>
public class ReadCacheTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Expected HTTP 200 but got {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> ListAsync(HttpClient client) => await JsonAsync(await client.GetAsync("/api/notifications", Ct));

    private static async Task<int> CountAsync(HttpClient client) =>
        (await JsonAsync(await client.GetAsync("/api/notifications/unread-count", Ct))).GetProperty("count").GetInt32();

    private static async Task AssertBothCachedAsync(TestNotification t, Guid account)
    {
        Assert.True(await t.Redis.KeyExistsAsync(CacheKeys.Notifications(account)), "the list should be cached");
        Assert.True(await t.Redis.KeyExistsAsync(CacheKeys.Unread(account)), "the count should be cached");
    }

    private static async Task AssertBothGoneAsync(TestNotification t, Guid account)
    {
        Assert.False(await t.Redis.KeyExistsAsync(CacheKeys.Notifications(account)), "the list should have been dropped");
        Assert.False(await t.Redis.KeyExistsAsync(CacheKeys.Unread(account)), "the count should have been dropped");
    }

    /// <summary>Seeds one unread notification and reads both views once, so both keys are cached.</summary>
    private static async Task<(Guid Account, HttpClient Client, Guid Id)> CachedAsync(TestNotification t)
    {
        var account = Guid.NewGuid();
        var id = await Seed.NotificationAsync(t, account, await t.DbNowAsync());
        var client = t.CustomerClient(account);
        Assert.Single((await ListAsync(client)).GetProperty("notifications").EnumerateArray());
        Assert.Equal(1, await CountAsync(client));
        await AssertBothCachedAsync(t, account);
        return (account, client, id);
    }

    [Fact]
    public async Task Unread_count_and_list_hit_then_miss_metrics()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var account = Guid.NewGuid();
        await Seed.NotificationAsync(t, account, await t.DbNowAsync());
        using var client = t.CustomerClient(account);
        using var metrics = new MetricCapture(t.Services);

        await ListAsync(client);
        await ListAsync(client);
        await CountAsync(client);
        await CountAsync(client);

        foreach (var endpoint in new[] { "list_notifications", "get_unread_count" })
        {
            Assert.Equal(1, metrics.Count("notification_read_seconds", ("endpoint", endpoint), ("cache", "miss")));
            Assert.Equal(1, metrics.Count("notification_read_seconds", ("endpoint", endpoint), ("cache", "hit")));
        }
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.Notifications(account)))!.Value, TimeSpan.Zero, ReadCache.PerUser);
        Assert.InRange((await t.Redis.KeyTimeToLiveAsync(CacheKeys.Unread(account)))!.Value, TimeSpan.Zero, ReadCache.PerUser);
    }

    [Fact]
    public async Task Mark_read_drops_both_keys()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, id) = await CachedAsync(t);
        using var _ = client;

        await client.PostAsJsonAsync("/api/notifications/read", new { ids = new[] { id } }, Ct);

        await AssertBothGoneAsync(t, account);
        Assert.True((await ListAsync(client)).GetProperty("notifications")[0].GetProperty("read").GetBoolean());
        Assert.Equal(0, await CountAsync(client));
    }

    [Fact]
    public async Task Mark_all_read_drops_both_keys()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, _) = await CachedAsync(t);
        using var __ = client;

        await client.PostAsJsonAsync("/api/notifications/read-all", new { }, Ct);

        await AssertBothGoneAsync(t, account);
        Assert.True((await ListAsync(client)).GetProperty("notifications")[0].GetProperty("read").GetBoolean());
        Assert.Equal(0, await CountAsync(client));
    }

    [Fact]
    public async Task New_notification_drops_both_keys()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, _) = await CachedAsync(t);
        using var _ = client;
        await Seed.ContactAsync(t, account, $"{account:N}@bloom.test", "Ada");

        await Consume.Async(t, OrderMessages.Paid, ConsumerTests.Payload(OrderMessages.Paid, account));

        await AssertBothGoneAsync(t, account);
        Assert.Equal(2, await CountAsync(client));
        Assert.Equal(2, (await ListAsync(client)).GetProperty("notifications").GetArrayLength());
    }

    [Fact]
    public async Task Duplicate_event_keeps_cache()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, _) = await CachedAsync(t);
        using var _ = client;
        await Seed.ContactAsync(t, account, $"{account:N}@bloom.test", "Ada");
        var id = Guid.NewGuid();
        await Consume.Async(t, OrderMessages.Paid, ConsumerTests.Payload(OrderMessages.Paid, account), id);
        Assert.Equal(2, await CountAsync(client));
        await ListAsync(client);
        await AssertBothCachedAsync(t, account);

        await Consume.Async(t, OrderMessages.Paid, ConsumerTests.Payload(OrderMessages.Paid, account), id); // ON CONFLICT DO NOTHING

        await AssertBothCachedAsync(t, account);
    }

    [Fact]
    public async Task Rolled_back_event_keeps_cache()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, _) = await CachedAsync(t);
        using var _ = client;
        await Seed.ContactAsync(t, account, $"{account:N}@bloom.test", "Ada");

        await Consume.Async(t, OrderMessages.Paid, ConsumerTests.Payload(OrderMessages.Paid, account), rollback: true);

        await AssertBothCachedAsync(t, account);
    }

    [Fact]
    public async Task Account_deleted_drops_both_keys()
    {
        await using var t = await TestNotification.StartAsync(containers);
        var (account, client, _) = await CachedAsync(t);
        using var _ = client;

        await Consume.Async(t, IdentityMessages.AccountDeleted, new AccountDeletedV1(account));

        await AssertBothGoneAsync(t, account);
        Assert.Empty((await ListAsync(client)).GetProperty("notifications").EnumerateArray());
        Assert.Equal(0, await CountAsync(client));
    }

    [Fact]
    public async Task Redis_down_reads_and_mark_read_still_work()
    {
        // The API subscribes to Redis at start, so it needs a Redis that is up then and is stopped afterwards (a dead address would fail the start).
        await using var redis = new RedisBuilder("redis:7.4").Build();
        await redis.StartAsync(Ct);
        await using var t = await TestNotification.StartAsync(containers, o => o.Config["Notification:Redis"] = redis.GetConnectionString());
        var account = Guid.NewGuid();
        var id = await Seed.NotificationAsync(t, account, await t.DbNowAsync());
        using var client = t.CustomerClient(account);
        await redis.StopAsync(Ct);

        Assert.Single((await ListAsync(client)).GetProperty("notifications").EnumerateArray());
        Assert.Equal(1, await CountAsync(client));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/notifications/read", new { ids = new[] { id } }, Ct)).StatusCode);
        Assert.Equal(0, await CountAsync(client));
    }
}
