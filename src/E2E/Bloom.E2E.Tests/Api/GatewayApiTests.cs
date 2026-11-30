using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Gateway edges (LLD 07 §5.3, §6): health, CORS, request limits, token rejection, the <c>auth</c> rate limit and revocation.
/// Not reachable black-box (they need a broken Redis, a second gateway pod or a replaced signing key), so not tested here:
/// G-05 and G-06 (Redis down), G-04 (duplicate revocation events), G-10 (JWKS rotation), G-08 (the stack trusts the test subnet, and the tests
/// rely on that header), the 30 s clock-skew edge of §6.1 and the 32 KB headers limit. G-07b (301 requests) and G-07c (4 checkouts) are not
/// asserted: G-07 proves the rate-limit path and the others differ only in numbers.
/// </summary>
public sealed class GatewayApiTests
{
    private static readonly HttpClient Raw = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    [Fact]
    public async Task HealthzIsOk() // LLD 07 §6.6
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(HttpMethod.Get, "/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task PreflightFromAllowedOriginIsAnswered() // LLD 07 §6.4: allowed origins, AllowCredentials, preflight cached 10 min
    {
        Stack.Require();
        var origin = Stack.Env("LT_ORIGIN");
        using var response = await Users.Anonymous().SendAsync(HttpMethod.Options, "/api/auth/sign-in", headers: Preflight(origin));
        Assert.True(response.IsSuccessStatusCode, $"Preflight answered {(int)response.StatusCode}");
        Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Credentials")));
        Assert.Equal("600", Assert.Single(response.Headers.GetValues("Access-Control-Max-Age")));
    }

    [Fact]
    public async Task PreflightFromForeignOriginGetsNoCorsHeaders() // LLD 07 §6.4
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(HttpMethod.Options, "/api/auth/sign-in", headers: Preflight("http://evil.example"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"), "a foreign origin must not be allowed");
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    // LLD 07 §6.5: 1 MB by default, 256 KB for the Stripe webhook, 64 KB for the Shippo webhook. 413 PAYLOAD_TOO_LARGE (§5.3).
    [Theory]
    [InlineData("/api/auth/sign-in", 1_048_577)]
    [InlineData("/webhooks/stripe", 262_145)]
    [InlineData("/webhooks/shippo/e2e-secret", 65_537)]
    public async Task BodyOverTheLimitIs413(string path, int bytes)
    {
        Stack.Require();
        // The helper client sends chunked JSON; the limit check reads Content-Length, so this sends a sized body itself.
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Stack.Gateway, path));
        request.Headers.Add("Origin", Stack.Env("LT_ORIGIN"));
        request.Headers.Add("X-Forwarded-For", Users.AnonymousIp());
        request.Headers.ExpectContinue = true; // the gateway answers 413 without reading the body and closes: without this the client can hit the reset while still writing it
        request.Content = new ByteArrayContent(new byte[bytes]);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var response = await Raw.SendAsync(request, TestContext.Current.CancellationToken);
        await response.ExpectGatewayErrorAsync(413, "PAYLOAD_TOO_LARGE");
    }

    // LLD 07 §5.3, §6.1: no token, not Bearer, garbage, and an HS256 token (G-02) are all refused.
    [Fact]
    public async Task MissingAndInvalidTokensAreRefused()
    {
        Stack.Require();
        var http = Users.Anonymous();
        await (await http.SendAsync(HttpMethod.Get, "/api/me/profile")).ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
        await (await http.SendAsync(HttpMethod.Get, "/api/me/profile", headers: Header("Basic dXNlcjpwYXNz"))).ExpectGatewayErrorAsync(401, "TOKEN_INVALID");
        await (await http.SendAsync(HttpMethod.Get, "/api/me/profile", headers: Header("Bearer not-a-jwt"))).ExpectGatewayErrorAsync(401, "TOKEN_INVALID");
        await (await http.SendAsync(HttpMethod.Get, "/api/me/profile", headers: Header("Bearer " + Hs256Token()))).ExpectGatewayErrorAsync(401, "TOKEN_INVALID");
    }

    // G-07: the 11th sign-in attempt of one IP within a minute is answered 429 with Retry-After (auth policy: 10 / 1 min, LLD 07 §4.2).
    [Fact]
    public async Task EleventhSignInFromOneIpIs429WithRetryAfter()
    {
        Stack.Require();
        var http = Users.Anonymous(); // a fresh IP and no WaitOutRateLimit
        var body = new { email = $"nobody-{Users.UniqueSuffix()}@e2e.bloom.test", password = Users.Password };
        for (var attempt = 1; attempt <= 10; attempt++)
            await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", body)).ExpectErrorAsync(401, "INVALID_CREDENTIALS");

        var limited = await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", body);
        var wait = limited.Headers.RetryAfter?.Delta;
        Assert.True(wait is { } seconds && seconds >= TimeSpan.FromSeconds(1) && seconds <= TimeSpan.FromSeconds(60), $"Retry-After was {wait}");
        await limited.ExpectGatewayErrorAsync(429, "RATE_LIMITED");
    }

    // G-03, LLD 07 §6.2 and §6.3: sign-out-everywhere publishes tokens-revoked; the gateway then rejects the older access token.
    [Fact]
    public async Task AccessTokenIsRevokedAfterSignOutEverywhere()
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        await customer.Http.GetJsonAsync("/api/me/profile"); // valid before
        await customer.Http.PostJsonAsync("/api/me/sign-out-everywhere");
        await (await AuthHelpers.RevokedAsync(customer.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
    }

    private static Dictionary<string, string> Preflight(string origin) => new()
    {
        ["Origin"] = origin,
        ["Access-Control-Request-Method"] = "POST",
        ["Access-Control-Request-Headers"] = "content-type",
    };

    private static Dictionary<string, string> Header(string authorization) => new() { ["Authorization"] = authorization };

    private static string Hs256Token()
    {
        static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var input = Part(new { alg = "HS256", typ = "JWT" })
            + "." + Part(new { sub = Guid.NewGuid(), typ = "customer", iss = "bloom-identity", aud = "bloom", iat = now, exp = now + 600 });
        return input + "." + Base64Url.EncodeToString(HMACSHA256.HashData(RandomNumberGenerator.GetBytes(32), Encoding.ASCII.GetBytes(input)));
    }
}
