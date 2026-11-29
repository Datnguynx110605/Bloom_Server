using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Bloom.E2E.Tests;

/// <summary>A label the Shippo fake issued (<c>GET /_e2e/shippo/labels</c>).</summary>
public sealed record FakeLabel(string TrackingNumber, string TransactionId, bool Voided);

/// <summary>The test controls of the fakes container (deploy/loadtest/fakes): Google ID tokens, Stripe payment, Shippo tracking.</summary>
public static class Fakes
{
    private static readonly HttpClient Http = new() { BaseAddress = Stack.Fakes };

    /// <summary>A Google ID token for <paramref name="email"/>, as the identity service's JWKS URL accepts it.</summary>
    public static async Task<string> GoogleIdTokenAsync(string email, string name)
    {
        using var response = await Http.PostAsJsonAsync("/google/id-token", new { email, name }, JsonSerializerOptions.Web, TestContext.Current.CancellationToken);
        var body = await Client.JsonAsync(response);
        return body.GetProperty("idToken").GetString()!;
    }

    /// <summary>Pays the open Stripe session and delivers its <c>checkout.session.completed</c> webhook to the gateway.</summary>
    public static Task PayAsync(string sessionId) => DeliverAsync($"/_e2e/stripe/sessions/{sessionId}/pay");

    /// <summary>Delivers the webhook of an already paid session again (same event id: Stripe delivers at least once, BI-03).</summary>
    public static Task ReplayWebhookAsync(string sessionId) => DeliverAsync($"/_e2e/stripe/sessions/{sessionId}/webhook");

    /// <summary>Sets the carrier status of a label and posts the Shippo tracking webhook once. <paramref name="status"/> is TRANSIT, DELIVERED, RETURNED, FAILURE or UNKNOWN.</summary>
    public static async Task TrackAsync(string trackingNumber, string status, string? substatus = null)
    {
        using var response = await Http.PostAsJsonAsync($"/_e2e/shippo/tracks/{trackingNumber}", new { status, substatus }, JsonSerializerOptions.Web, TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"The gateway answered the Shippo webhook with {(int)response.StatusCode}");
    }

    /// <summary>The newest label bought for a shipment, or null while fulfillment has not bought one (poll for it).</summary>
    public static async Task<FakeLabel?> LabelAsync(Guid shipmentId)
    {
        using var response = await Http.GetAsync($"/_e2e/shippo/labels?metadata={Uri.EscapeDataString("bloom:" + shipmentId.ToString("D"))}", TestContext.Current.CancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await response.Content.ReadFromJsonAsync<FakeLabel>(JsonSerializerOptions.Web, TestContext.Current.CancellationToken);
    }

    /// <summary>The Stripe session id of a checkout URL: its last path segment (<c>https://checkout.stripe.test/{id}</c>).</summary>
    public static string SessionIdFromCheckoutUrl(string url) => new Uri(url).Segments[^1].TrimEnd('/');

    private static async Task DeliverAsync(string path)
    {
        using var response = await Http.PostAsync(path, null, TestContext.Current.CancellationToken);
        var body = await Client.JsonAsync(response); // 404 unknown session, 409 session in the wrong state
        Assert.True(body.GetProperty("delivered").GetBoolean(), "The gateway did not accept the Stripe webhook after the fake's retries");
    }
}
