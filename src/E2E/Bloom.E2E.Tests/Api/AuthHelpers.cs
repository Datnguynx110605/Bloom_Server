using System.Text.Json;

namespace Bloom.E2E.Tests;

/// <summary>Token helpers shared by the identity and gateway API tests.</summary>
internal static class AuthHelpers
{
    /// <summary>A claim of an access token (LLD 06 §4.3), for example <c>sid</c>, as text.</summary>
    public static string Claim(string accessToken, string name)
    {
        var payload = accessToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=')));
        return claims.RootElement.GetProperty(name).ToString();
    }

    /// <summary>
    /// Polls <c>GET /api/me/profile</c> until the gateway rejects the token (the <c>tokens-revoked</c> message reaches it asynchronously,
    /// LLD 07 §6.3), then returns that 401 response for the caller to assert on.
    /// </summary>
    public static async Task<HttpResponseMessage> RevokedAsync(Client client)
    {
        await Poll.UntilAsync(
            async () =>
            {
                using var response = await client.SendAsync(HttpMethod.Get, "/api/me/profile");
                return (int)response.StatusCode;
            },
            status => status == 401,
            "the gateway to reject the revoked access token");
        return await client.SendAsync(HttpMethod.Get, "/api/me/profile");
    }
}
