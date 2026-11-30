using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// The dead-letter admin routes of all eight services through the gateway (00-reliability §7.7, §8, T-24; LLD-ADR-009; LLD 07 §5.1). A healthy stack has empty DLQs, so the happy case is the
/// empty one: queues listed with their counts, nothing to peek, replay-all replays nothing. The documented refusals are tested against the real routes: an unknown queue, an unknown message and
/// a caller who is not an admin.
///
/// Not reachable black-box, so not tested here: a message in a DLQ. Nothing from outside the stack can make a consumer dead-letter (there is no broker access), so T-09 (replay processes the
/// message once), T-20 (replay-all of 3 messages, 3 audit events), T-23 (<c>DLQ_BUSY</c>), the discard audit event and the order after a full pass are the owning services' unit tests.
/// Likewise, <c>{service}</c> not equal to the hosting service is unreachable: the gateway picks the upstream from it (LLD 07 §5.1).
/// </summary>
public sealed class DlqApiTests
{
    private const string Dlq = "/api/admin/dlq";
    private const string UnknownQueue = "e2e-no-such-queue.dlq";

    private static readonly string[] AllServices = ["catalog", "inventory", "launch", "order", "payment", "fulfillment", "identity", "notification"]; // LLD 07 §5.1

    public static IEnumerable<object[]> Services => AllServices.Select(s => new object[] { s });

    // ---- the happy case: an empty DLQ (00-reliability §7.7) ----

    [Theory]
    [MemberData(nameof(Services))]
    public async Task ServiceListsItsQueuesAndAnEmptyOnePeeksAndReplaysNothing(string service) // 00-reliability §7.7 ListDeadLetterQueues, PeekDeadLetters, ReplayAllDeadLetters
    {
        Stack.Require();
        var admin = await Users.AdminAsync();

        var queues = Items(await admin.Http.GetJsonAsync($"{Dlq}/{service}/queues"), "queues");
        Assert.NotEmpty(queues); // every service consumes at least one message type
        Assert.All(queues, q =>
        {
            var name = Text(q, "name");
            Assert.StartsWith(service + ".", name, StringComparison.Ordinal); // 00-reliability §6: <service>.<handler>.dlq
            Assert.EndsWith(".dlq", name, StringComparison.Ordinal);
            Assert.True(Cents(q, "messageCount") >= 0);
        });
        Assert.Equal(queues.Length, queues.Select(q => Text(q, "name")).Distinct().Count());

        var empty = queues.FirstOrDefault(q => Cents(q, "messageCount") == 0);
        Assert.True(empty.ValueKind == JsonValueKind.Object, $"{service}: every dead-letter queue holds messages, so the stack is not healthy: {string.Join(", ", queues.Select(q => q.GetRawText()))}");
        var queue = Text(empty, "name");
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Dlq}/{service}/queues/{queue}/messages"), "messages"));
        Assert.Empty(Items(await admin.Http.GetJsonAsync($"{Dlq}/{service}/queues/{queue}/messages?limit=100"), "messages"));
        var replayed = await admin.Http.PostJsonAsync($"{Dlq}/{service}/queues/{queue}:replay-all");
        Assert.Equal(0, Cents(replayed, "replayedCount"));
        Assert.Equal(0, Cents(Items(await admin.Http.GetJsonAsync($"{Dlq}/{service}/queues"), "queues").Single(q => Text(q, "name") == queue), "messageCount"));
    }

    // ---- the documented refusals ----

    [Theory]
    [MemberData(nameof(Services))]
    public async Task AnUnknownMessageOrQueueIsNotFound(string service) // 00-reliability §7.7 table, §8: DLQ_MESSAGE_NOT_FOUND, DLQ_NOT_FOUND
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var queue = Text((Items(await admin.Http.GetJsonAsync($"{Dlq}/{service}/queues"), "queues")).First(), "name");
        var messageId = Guid.NewGuid();

        // A queue of the service, a message that is not in it: after the full pass.
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Dlq}/{service}/queues/{queue}/messages/{messageId}:replay")).ExpectErrorAsync(404, "DLQ_MESSAGE_NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Delete, $"{Dlq}/{service}/queues/{queue}/messages/{messageId}")).ExpectErrorAsync(404, "DLQ_MESSAGE_NOT_FOUND");

        // A queue that is not one of the service's DLQs (§7.7: role, then service, then queue).
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Dlq}/{service}/queues/{UnknownQueue}/messages")).ExpectErrorAsync(404, "DLQ_NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Dlq}/{service}/queues/{UnknownQueue}/messages/{messageId}:replay")).ExpectErrorAsync(404, "DLQ_NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"{Dlq}/{service}/queues/{UnknownQueue}:replay-all")).ExpectErrorAsync(404, "DLQ_NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Delete, $"{Dlq}/{service}/queues/{UnknownQueue}/messages/{messageId}")).ExpectErrorAsync(404, "DLQ_NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Dlq}/{service}/queues/{queue}.x/messages")).ExpectErrorAsync(404, "DLQ_NOT_FOUND"); // only whole DLQ names
    }

    [Fact]
    public async Task AnUnknownServiceHasNoRoute() // LLD 07 §5.1: {service} is one of the eight names; anything else is 404
    {
        Stack.Require();
        var admin = await Users.AdminAsync();

        await (await admin.Http.SendAsync(HttpMethod.Get, $"{Dlq}/e2e-bogus/queues")).ExpectGatewayErrorAsync(404, "ROUTE_NOT_FOUND");
    }

    // ---- who may call (00-reliability §7.7, §8, T-24; LLD 07 §5.1) ----

    private static readonly (string Method, string Path)[] Routes =
    [
        ("GET", "queues"),
        ("GET", "queues/order.e2e.dlq/messages"),
        ("POST", "queues/order.e2e.dlq/messages/00000000-0000-0000-0000-000000000001:replay"),
        ("POST", "queues/order.e2e.dlq:replay-all"),
        ("DELETE", "queues/order.e2e.dlq/messages/00000000-0000-0000-0000-000000000001"),
    ];

    public static IEnumerable<object[]> RouteRows => Routes.Select(r => new object[] { r.Method, $"{Dlq}/order/{r.Path}" });

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), path);
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task CustomerCannotUseTheRoutes(string method, string path) // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), path);
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Theory]
    [InlineData("support")]
    [InlineData("warehouse")]
    [InlineData("catalog_manager")]
    public async Task OnlyAdminsUseTheRoutes(string role) // 00-reliability §7.7 (Admin only), T-24; LLD 07 §5.1
    {
        Stack.Require();
        var staff = await Users.StaffAsync(role);
        foreach (var (method, path) in Routes)
        {
            using var response = await staff.Http.SendAsync(new HttpMethod(method), $"{Dlq}/order/{path}");
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED"); // before the queue is looked up: the unknown queue is not reported
        }
    }
}
