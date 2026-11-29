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

    /// <summary>A loopback HTTP server that answers 504 to the first <c>failuresPerPath</c> calls of each path, then 200.</summary>
    private sealed class StubGateway : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();
        private readonly int _failuresPerPath;

        public StubGateway(int failuresPerPath)
        {
            _failuresPerPath = failuresPerPath;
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
                context.Response.StatusCode = _calls.AddOrUpdate(path, 1, (_, n) => n + 1) <= _failuresPerPath ? 504 : 200;
                context.Response.Close();
            }
        }
    }
}
