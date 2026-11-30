using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Bloom.E2E.Tests;

/// <summary>Self-tests of the helpers. They need no stack.</summary>
public sealed class InfrastructureTests
{
    // Review Focus 1: a cold service can answer 504 once; only a repeat-safe request is retried.
    [Fact]
    public async Task RetriesOnlySafeRequestsOn504()
    {
        using var stub = new StubGateway(failuresPerPath: 2);
        var client = new Client("100.64.0.1", null, stub.Uri) { RetryDelay = TimeSpan.FromMilliseconds(10) };

        using var get = await client.SendAsync(HttpMethod.Get, "/get");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(3, stub.Calls("/get"));

        using var keyed = await client.SendAsync(HttpMethod.Post, "/keyed", new { a = 1 }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, keyed.StatusCode);
        Assert.Equal(3, stub.Calls("/keyed"));

        using var unkeyed = await client.SendAsync(HttpMethod.Post, "/unkeyed", new { a = 1 });
        Assert.Equal(HttpStatusCode.GatewayTimeout, unkeyed.StatusCode);
        Assert.Equal(1, stub.Calls("/unkeyed"));
    }

    // R4: staff clients share the admin bucket across parallel tests and wait out a 429; customers never do, so rate-limit tests see it.
    [Fact]
    public async Task StaffClientWaitsOut429CustomerDoesNot()
    {
        using var stub = new StubGateway(failuresPerPath: 1, failureStatus: 429);
        var staff = new Client("100.127.255.2", null, stub.Uri) { WaitOutRateLimit = true };
        var customer = new Client("100.64.0.2", null, stub.Uri);

        using var staffGet = await staff.SendAsync(HttpMethod.Get, "/staff-get");
        Assert.Equal(HttpStatusCode.OK, staffGet.StatusCode);
        Assert.Equal(2, stub.Calls("/staff-get"));

        using var staffPost = await staff.SendAsync(HttpMethod.Post, "/staff-post", new { a = 1 }); // a 429 never reached a service: any method may repeat
        Assert.Equal(HttpStatusCode.OK, staffPost.StatusCode);
        Assert.Equal(2, stub.Calls("/staff-post"));

        using var customerGet = await customer.SendAsync(HttpMethod.Get, "/customer-get");
        Assert.Equal(HttpStatusCode.TooManyRequests, customerGet.StatusCode);
        Assert.Equal(1, stub.Calls("/customer-get"));
    }

    // Argon2id gate: only the POST routes that hash or verify a password take a slot (LLD 06 §6.1, ID-07).
    [Theory]
    [InlineData("POST", "/api/auth/sign-in", true)]
    [InlineData("POST", "/api/auth/sign-up/complete", true)]
    [InlineData("POST", "/api/auth/staff/invitations/accept", true)]
    [InlineData("POST", "/api/auth/password-reset/confirm", true)]
    [InlineData("POST", "/api/me/password", true)]
    [InlineData("POST", "/api/auth/sign-in?x=1", true)]
    [InlineData("GET", "/api/auth/sign-in", false)]
    [InlineData("POST", "/api/auth/google", false)]
    [InlineData("POST", "/api/auth/staff/mfa", false)]
    [InlineData("POST", "/api/auth/sign-up/verify", false)]
    [InlineData("POST", "/api/auth/password-reset/request", false)]
    [InlineData("POST", "/auth/refresh", false)]
    public void PasswordHashingGateCoversOnlyArgon2Routes(string method, string path, bool gated) =>
        Assert.Equal(gated, Client.RunsArgon2(new HttpMethod(method), path));

    // Review Focus 2
    [Fact]
    public async Task PollReportsLastValueOnTimeout()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            Poll.UntilAsync(() => Task.FromResult("stuck-at-7"), v => v == "never", "the order to be paid", TimeSpan.FromMilliseconds(600)));
        Assert.Contains("the order to be paid", failure.Message);
        Assert.Contains("Last value: stuck-at-7", failure.Message);
    }

    [Fact]
    public void SessionIdFromCheckoutUrlTakesLastSegment() =>
        Assert.Equal("cs_test_abc123", Fakes.SessionIdFromCheckoutUrl("https://checkout.stripe.test/cs_test_abc123"));

    [Fact]
    public void ExtractCodeFindsSixDigits()
    {
        var mail = new MailpitMessage("Your Bloom code", "Use this code to finish creating your account.\n\n482913\n\nReference 1234567 is not a code.", "<strong>482913</strong>");
        Assert.Equal("482913", mail.ExtractCode());
    }

    // RFC 6238 appendix B: SHA-1, secret "12345678901234567890" (base32 below), T = 59 s gives 94287082, so 287082 with six digits.
    [Fact]
    public void TotpMatchesRfc6238Vector() =>
        Assert.Equal("287082", Users.TotpCode("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", DateTimeOffset.FromUnixTimeSeconds(59)));

    /// <summary>A loopback HTTP server that answers <c>failureStatus</c> (with <c>Retry-After: 0</c>) to the first <c>failuresPerPath</c> calls of each path, then 200.</summary>
    private sealed class StubGateway : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();
        private readonly int _failuresPerPath;
        private readonly int _failureStatus;

        public StubGateway(int failuresPerPath, int failureStatus = 504)
        {
            _failuresPerPath = failuresPerPath;
            _failureStatus = failureStatus;
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Uri = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(Uri.ToString());
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public Uri Uri { get; }

        public int Calls(string path) => _calls.GetValueOrDefault(path);

        public void Dispose() => _listener.Close();

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return; // closed by Dispose
                }

                var path = context.Request.Url!.AbsolutePath;
                var failing = _calls.AddOrUpdate(path, 1, (_, n) => n + 1) <= _failuresPerPath;
                context.Response.StatusCode = failing ? _failureStatus : 200;
                if (failing) context.Response.Headers["Retry-After"] = "0";
                context.Response.Close();
            }
        }
    }
}
