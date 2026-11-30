using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Bloom.E2E.Tests;

/// <summary>
/// One simulated user: its own <c>X-Forwarded-For</c> (so the gateway's rate limits apply per user, LLD 07 §6.4), its bearer token and its
/// <c>bloom_rt</c> refresh cookie. Every request sends the load-test <c>Origin</c>.
/// </summary>
public sealed class Client
{
    private const int MaxRetries = 10;
    private const int MaxRateLimitWaits = 60;
    private const string RefreshCookieName = "bloom_rt=";

    // UseCookies is off: the cookie is Secure and Path=/auth/refresh (LLD 06 §4.3), so a CookieContainer would never send it over http.
    private static readonly HttpClient Shared = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    // Identity hashes or verifies with Argon2id at m = 64 MiB (LLD 06 §6.1, ID-07); the load-test overlay caps the container at 320 MiB, so more
    // than a few at once get it OOM-killed (two at once still did). These are the POST routes that reach PasswordHasher.Hash / Verify / VerifyDummy (Google sign-in does not).
    private static readonly SemaphoreSlim PasswordHashing = new(1);
    private static readonly HashSet<string> Argon2Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/auth/sign-in",
        "/api/auth/sign-up/complete",
        "/api/auth/staff/invitations/accept",
        "/api/auth/password-reset/confirm",
        "/api/me/password",
    };

    private readonly string _ip;
    private readonly Uri? _baseUri;

    public Client(string ip, string? token = null) : this(ip, token, null)
    {
    }

    internal Client(string ip, string? token, Uri? baseUri)
    {
        _ip = ip;
        _baseUri = baseUri;
        Token = token;
    }

    public string? Token { get; set; }

    /// <summary>The value of the <c>bloom_rt</c> cookie the last response set; sent only to <c>/auth/refresh</c>.</summary>
    public string? RefreshCookie { get; set; }

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Opt-in for staff clients, which share the admin rate-limit bucket (120/min) across tests (one test after another still spends the same minute): a 429 is waited out for its
    /// <c>Retry-After</c> (1 s when absent), at most 60 times, then returned. Off for customer and anonymous clients, so rate-limit tests see the 429.
    /// A 429 is answered by the gateway before the request reaches a service, so repeating any method is safe.
    /// </summary>
    public bool WaitOutRateLimit { get; init; }

    /// <summary>
    /// Sends one request. A 504 (a service answering its first call after a start can outlast the gateway's 5 s) is retried, at most 10 times
    /// 1 s apart, but only when repeating is safe: a GET, or a request that carries an <c>Idempotency-Key</c>. A 429 is waited out only when
    /// <see cref="WaitOutRateLimit"/> is set. Nothing else is retried.
    /// </summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body = null, Guid? idempotencyKey = null, IDictionary<string, string>? headers = null)
    {
        var safeToRepeat = method == HttpMethod.Get || idempotencyKey is not null || (headers?.ContainsKey("Idempotency-Key") ?? false);
        var cancel = TestContext.Current.CancellationToken;
        for (int timeouts = 0, throttles = 0; ;)
        {
            using var request = Build(method, path, body, idempotencyKey, headers);
            var gated = RunsArgon2(method, path);
            if (gated) await PasswordHashing.WaitAsync(cancel);
            HttpResponseMessage response;
            try
            {
                response = await Shared.SendAsync(request, cancel); // awaited, so the request outlives the send
            }
            finally
            {
                if (gated) PasswordHashing.Release(); // held for the call only, not for the retry sleeps below
            }

            TimeSpan wait;
            if (response.StatusCode == HttpStatusCode.GatewayTimeout && safeToRepeat && timeouts < MaxRetries)
            {
                timeouts++;
                wait = RetryDelay;
            }
            else if (response.StatusCode == HttpStatusCode.TooManyRequests && WaitOutRateLimit && throttles < MaxRateLimitWaits)
            {
                throttles++;
                wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
            }
            else
            {
                KeepRefreshCookie(response);
                return response;
            }

            response.Dispose();
            await Task.Delay(wait, cancel);
        }
    }

    internal static bool RunsArgon2(HttpMethod method, string path) =>
        method == HttpMethod.Post && Argon2Routes.Contains(path.Split('?')[0].TrimEnd('/'));

    public async Task<JsonElement> GetJsonAsync(string path, IDictionary<string, string>? headers = null) =>
        await JsonAsync(await SendAsync(HttpMethod.Get, path, headers: headers));

    public async Task<JsonElement> PostJsonAsync(string path, object? body = null, Guid? idempotencyKey = null, IDictionary<string, string>? headers = null) =>
        await JsonAsync(await SendAsync(HttpMethod.Post, path, body, idempotencyKey, headers));

    public async Task<JsonElement> PutJsonAsync(string path, object? body = null, Guid? idempotencyKey = null, IDictionary<string, string>? headers = null) =>
        await JsonAsync(await SendAsync(HttpMethod.Put, path, body, idempotencyKey, headers));

    public async Task<JsonElement> DeleteAsync(string path, IDictionary<string, string>? headers = null) =>
        await JsonAsync(await SendAsync(HttpMethod.Delete, path, headers: headers));

    /// <summary>Asserts a 2xx status (the body is in the failure message) and returns the JSON body, or <c>{}</c> when it is empty. Disposes the response.</summary>
    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(
                response.IsSuccessStatusCode,
                $"Expected 2xx but got {(int)response.StatusCode} for {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: {text}");
            if (string.IsNullOrWhiteSpace(text)) return EmptyObject;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
    }

    private HttpRequestMessage Build(HttpMethod method, string path, object? body, Guid? idempotencyKey, IDictionary<string, string>? headers)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUri ?? Stack.Gateway, path));
        request.Headers.Add("Origin", Stack.Env("LT_ORIGIN"));
        request.Headers.Add("X-Forwarded-For", _ip);
        if (Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonSerializerOptions.Web);
        if (idempotencyKey is { } key) request.Headers.Add("Idempotency-Key", key.ToString("D"));
        if (RefreshCookie is not null && path.StartsWith("/auth/refresh", StringComparison.Ordinal)) request.Headers.Add("Cookie", RefreshCookieName + RefreshCookie);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.Remove(name); // a test may override Origin, Authorization or Cookie on purpose
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    private void KeepRefreshCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies)) return;
        foreach (var cookie in cookies.Where(c => c.StartsWith(RefreshCookieName, StringComparison.Ordinal)))
        {
            var value = cookie[RefreshCookieName.Length..].Split(';')[0];
            RefreshCookie = value.Length == 0 ? null : value;
        }
    }
}
