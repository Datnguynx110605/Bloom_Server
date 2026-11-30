using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using static Bloom.E2E.Tests.OrderFlow;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// The notification API and its hub through the gateway (LLD 09 §5.1, §5.2, §5.3, §6.3, §9, §11; LLD 07 §5.1; NR-06). The in-app notification of a paid order (<c>order.confirmed</c>, LLD 09 §5.3)
/// is the one every test here can make from outside: it needs only a customer and a payment through the fake. Every test makes its own customers, so the suite can run twice on one stack.
///
/// Not reachable black-box, so not tested here:
/// - The other notification types and their emails: the flow tests (Tasks 10 and 11) follow an order through ship, delivery, return and refund and read Mailpit.
/// - The 20-per-page keyset paging with a real next-page token needs 21 notifications of one customer, which is 21 paid orders; only the token's validation is checked.
/// - The 15 minute connection lifetime (N-05), the backplane (N-07), the 100k-socket sizing (N-12), the retention purge (N-11), the account-deleted cleanup (N-10) and the email jobs (N-01 to N-03, N-08, N-09).
/// - The metrics <c>ws_rejected_total</c> and <c>ws_connections</c> (LLD 09 §10).
/// </summary>
public sealed class NotificationApiTests
{
    private const string Hub = "/api/notifications/hub";
    private static readonly TimeSpan SocketWait = TimeSpan.FromSeconds(30);

    // ---- (b) no token, (c) wrong kind of caller (LLD 09 §5.1 customers only; LLD 07 §5.1) ----

    private static readonly (string Method, string Path)[] Routes =
    [
        ("GET", "/api/notifications"),
        ("GET", "/api/notifications/unread-count"),
        ("POST", "/api/notifications/read"),
        ("POST", "/api/notifications/read-all"),
        ("GET", "/api/notifications/ws-ticket"),
    ];

    public static IEnumerable<object[]> RouteRows => Routes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task RoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), path, method == "GET" ? null : new { });
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(RouteRows))]
    public async Task StaffCannotUseCustomerRoutes(string method, string path) // LLD 09 §5.1 (Customer), §5.4 ROLE_NOT_ALLOWED; LLD 07 §5.1
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        using var response = await admin.Http.SendAsync(new HttpMethod(method), path, method == "GET" ? null : new { });
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    // ---- list, unread count, mark read (LLD 09 §5.1, §5.3, §5.4, §9) ----

    [Fact]
    public async Task ANewCustomerHasNoNotifications() // LLD 09 §5.1 ListNotifications, GetUnreadCount
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();

        var list = await customer.Http.GetJsonAsync("/api/notifications");
        Assert.Empty(Items(list, "notifications"));
        Assert.Equal("", Text(list, "nextPageToken")); // doc-silent in LLD 09 (the proto comment says an empty next_page_token marks the last page)
        Assert.Equal(0, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));
    }

    [Fact]
    public async Task PaidOrdersAreListedNewestFirstCountedAndMarkedRead() // LLD 09 §5.1, §5.3 (order.paid -> order.confirmed, in-app), §9 (own notifications only), NR-06 not involved
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var customer = await Users.GoogleCustomerAsync();
        var other = await Users.GoogleCustomerAsync();

        await PaidOrderAsync(customer, sku);
        var first = await ConfirmationAsync(customer, 1);
        Assert.Equal("order.confirmed", Text(first[0], "type"));
        Assert.True(Guid.TryParse(Id(first[0]), out _));
        Assert.False(string.IsNullOrEmpty(Text(first[0], "title")));
        Assert.False(string.IsNullOrEmpty(Text(first[0], "link")));
        Assert.False(first[0].TryGetProperty("read", out var read) && read.GetBoolean());
        Assert.InRange((DateTimeOffset.UtcNow - DateTimeOffset.Parse(Text(first[0], "createdAt"))).TotalMinutes, -10, 5); // the lower bound allows for VM clock drift
        Assert.Equal(1, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));

        // Marking one read: the count drops, the item shows it, and an id that is not yours or does not exist is ignored (LLD 09 §5.4).
        await Client.JsonAsync(await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = new[] { Guid.NewGuid().ToString() } }));
        Assert.Equal(1, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));
        await PaidOrderAsync(other, sku);
        var othersId = Id((await ConfirmationAsync(other, 1))[0]);
        await Client.JsonAsync(await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = new[] { othersId } }));
        Assert.Equal(1, Cents(await other.Http.GetJsonAsync("/api/notifications/unread-count"), "count")); // not the caller's: nothing changed
        await Client.JsonAsync(await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = new[] { Id(first[0]) } }));
        Assert.Equal(0, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));
        Assert.True((await ConfirmationAsync(customer, 1))[0].GetProperty("read").GetBoolean());

        // A second order: newest first, one unread, then read-all.
        await PaidOrderAsync(customer, sku);
        var both = await ConfirmationAsync(customer, 2);
        Assert.True(DateTimeOffset.Parse(Text(both[0], "createdAt")) >= DateTimeOffset.Parse(Text(both[1], "createdAt")));
        Assert.Equal(Id(first[0]), Id(both[1]));
        Assert.Equal(1, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));
        await Client.JsonAsync(await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read-all", new { }));
        Assert.Equal(0, Cents(await customer.Http.GetJsonAsync("/api/notifications/unread-count"), "count"));
        Assert.All(await ConfirmationAsync(customer, 2), n => Assert.True(n.GetProperty("read").GetBoolean()));
        Assert.Equal(1, Cents(await other.Http.GetJsonAsync("/api/notifications/unread-count"), "count")); // read-all touches the caller's own only
        Assert.DoesNotContain(Items(await customer.Http.GetJsonAsync("/api/notifications"), "notifications"), n => Id(n) == othersId);
    }

    [Fact]
    public async Task ListAndMarkReadRefuseBadInput() // LLD 09 §5.4 VALIDATION_FAILED (bad page token, MarkRead ids), plan N9
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();

        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/notifications?pageToken=not-a-token")).ExpectValidationAsync("page_token");
        await (await customer.Http.SendAsync(HttpMethod.Get, "/api/notifications?pageToken=AAAA")).ExpectValidationAsync("page_token");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { })).ExpectValidationAsync("ids");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = Array.Empty<string>() })).ExpectValidationAsync("ids");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = new[] { "not-a-uuid" } })).ExpectValidationAsync("ids");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid().ToString()).ToArray() })).ExpectValidationAsync("ids");
        await Client.JsonAsync(await customer.Http.SendAsync(HttpMethod.Post, "/api/notifications/read", new { ids = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString()).ToArray() })); // 100 is the limit
    }

    // ---- the ticket and the hub (LLD 09 §5.1, §5.2, §6.3, §9; LLD 07 §5.1; N-04, NR-06) ----

    [Fact]
    public async Task EachWsTicketIsNew() // LLD 09 §5.1, §6.3 (single use)
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();

        var (one, two) = (await TicketAsync(customer), await TicketAsync(customer));
        Assert.NotEqual(one, two);
    }

    [Fact]
    public async Task HubPushesTheOrderConfirmationToAConnectedCustomer() // LLD 09 §6.3 (ticket connects, group user:{accountId}, push after commit), §5.1 message notification, §9 (only id, type, title, link, createdAt)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var (_, sku) = await Shop.ProductAsync(admin);
        var customer = await Users.GoogleCustomerAsync();

        using var socket = await ConnectedAsync(await TicketAsync(customer));
        await PaidOrderAsync(customer, sku);
        var push = await NextPushAsync(socket);
        Assert.Equal("order.confirmed", Text(push, "type"));
        Assert.False(string.IsNullOrEmpty(Text(push, "title")));
        Assert.False(string.IsNullOrEmpty(Text(push, "link")));
        Assert.InRange((DateTimeOffset.UtcNow - DateTimeOffset.Parse(Text(push, "createdAt"))).TotalMinutes, -10, 5); // the lower bound allows for VM clock drift
        Assert.Equal(["createdAt", "id", "link", "title", "type"], push.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(Id((await ConfirmationAsync(customer, 1))[0]), Text(push, "id")); // the pushed row is the stored one
    }

    [Fact]
    public async Task HubRefusesAReusedTicketAndOnlyThatOne() // LLD 09 §5.1 (401 for the ticket), §6.3 (GETDEL, single use), §7, N-04
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        var ticket = await TicketAsync(customer);

        using (await ConnectedAsync(ticket)) { }
        Assert.Equal(401, await StatusAsync(ticket));
        Assert.Equal(101, await StatusAsync(await TicketAsync(customer))); // a fresh ticket still connects
    }

    [Fact]
    public async Task HubRefusesAMissingOrUnknownTicket() // LLD 09 §5.1 (401), §9
    {
        Stack.Require();

        Assert.Equal(401, await StatusAsync(null));
        Assert.Equal(401, await StatusAsync(""));
        Assert.Equal(401, await StatusAsync("e2e-no-such-ticket"));
    }

    [Fact]
    public async Task HubRefusesAForeignOrigin() // LLD 09 §5.1 (403 for the Origin), §5.2, §9 (cross-site WebSocket hijacking); LLD 07 §5.1
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        var ticket = await TicketAsync(customer);

        Assert.Equal(403, await StatusAsync(ticket, "https://evil.example"));
        Assert.Equal(403, await StatusAsync(ticket, "")); // no Origin at all: doc-silent (LLD 09 §9 only says the Origin must be allowed; code treats a missing one as not allowed)
    }

    [Fact]
    public async Task HubRefusesARequestThatIsNotAWebSocketUpgrade() // LLD 09 §5.1 (400)
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();

        using var response = await Users.Anonymous().SendAsync(HttpMethod.Get, $"{Hub}?ticket={await TicketAsync(customer)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SigningOutEverywhereClosesTheOpenSocket() // LLD 09 §6.3 Revocation, §5.3 tokens-revoked, N-06, NR-06
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var socket = await ConnectedAsync(await TicketAsync(customer));

        await customer.Http.PostJsonAsync("/api/me/sign-out-everywhere");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(SocketWait);
        var closed = false;
        try
        {
            while (!closed) closed = await ReceiveFramesAsync(socket, timeout.Token) is null;
        }
        catch (WebSocketException)
        {
            closed = true; // the server dropped the connection without a close handshake
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            Assert.Fail($"The socket was still open {SocketWait.TotalSeconds:0} s after the customer signed out everywhere");
        }

        Assert.True(closed);
    }

    // ---- helpers ----

    /// <summary>The customer's notifications (newest first) once there are <paramref name="count"/> of them (the consumer runs after the order is paid).</summary>
    private static async Task<JsonElement[]> ConfirmationAsync(Customer customer, int count) =>
        await Poll.UntilAsync(
            async () => Items(await customer.Http.GetJsonAsync("/api/notifications"), "notifications"),
            list => list.Length >= count,
            $"{count} notification(s) of customer {customer.Id}");

    private static async Task<string> TicketAsync(Customer customer)
    {
        var ticket = Text(await customer.Http.GetJsonAsync("/api/notifications/ws-ticket"), "ticket");
        Assert.False(string.IsNullOrEmpty(ticket));
        return ticket;
    }

    private static Uri HubUri(string? ticket) =>
        new UriBuilder(new Uri(Stack.Gateway, ticket is null ? Hub : $"{Hub}?ticket={Uri.EscapeDataString(ticket)}")) { Scheme = "ws" }.Uri;

    /// <summary>Tries the WebSocket upgrade as a browser tab of a new customer would. 101 when it opened (the socket is returned), else the status the gateway or notification answered.</summary>
    private static async Task<(int Status, ClientWebSocket? Socket)> TryConnectAsync(string? ticket, string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (origin != "") socket.Options.SetRequestHeader("Origin", origin ?? Stack.Env("LT_ORIGIN"));
        socket.Options.SetRequestHeader("X-Forwarded-For", Users.CustomerIp());
        try
        {
            await socket.ConnectAsync(HubUri(ticket), TestContext.Current.CancellationToken);
            return (101, socket);
        }
        catch (WebSocketException)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            return (status, null);
        }
    }

    private static async Task<int> StatusAsync(string? ticket, string? origin = null)
    {
        var (status, socket) = await TryConnectAsync(ticket, origin);
        socket?.Dispose();
        return status;
    }

    /// <summary>An open hub connection after the SignalR JSON handshake (an empty object answers it).</summary>
    private static async Task<ClientWebSocket> ConnectedAsync(string ticket)
    {
        var (status, socket) = await TryConnectAsync(ticket);
        Assert.Equal(101, status);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(SocketWait);
        await socket!.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, timeout.Token);
        var frames = await ReceiveFramesAsync(socket, timeout.Token);
        Assert.Equal("{}", Assert.Single(frames!));
        return socket;
    }

    /// <summary>The first <c>notification</c> invocation the hub sends (pings and other frames are skipped). Its argument is the pushed message.</summary>
    private static async Task<JsonElement> NextPushAsync(ClientWebSocket socket)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(SocketWait);
        try
        {
            while (true)
            {
                var frames = await ReceiveFramesAsync(socket, timeout.Token);
                Assert.True(frames is not null, "The hub closed the connection before it pushed");
                foreach (var frame in frames)
                {
                    using var doc = JsonDocument.Parse(frame);
                    if (doc.RootElement.TryGetProperty("target", out var target) && target.GetString() == "notification") return doc.RootElement.GetProperty("arguments")[0].Clone();
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new Xunit.Sdk.XunitException($"No notification was pushed within {SocketWait.TotalSeconds:0} s");
        }
    }

    /// <summary>One WebSocket message split into SignalR frames (each ends with U+001E), or null when the server closed the connection.</summary>
    private static async Task<string[]?> ReceiveFramesAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var text = new StringBuilder();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            text.Append(Encoding.UTF8.GetString(buffer, 0, part.Count));
            if (part.EndOfMessage) return text.ToString().Split('\u001e', StringSplitOptions.RemoveEmptyEntries);
        }
    }
}
