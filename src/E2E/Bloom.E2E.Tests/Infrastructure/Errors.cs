using System.Text.Json;

namespace Bloom.E2E.Tests;

public static class Errors
{
    /// <summary>
    /// Asserts the HTTP status and the <c>bloom</c> <c>ErrorInfo</c> reason, and returns the <c>ErrorInfo</c> element (same contract as the order tests'
    /// <c>Api.cs</c>). A body that is not the expected error JSON fails with the raw body text.
    /// </summary>
    public static async Task<JsonElement> ExpectErrorAsync(this HttpResponseMessage response, int status, string reason)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(status == (int)response.StatusCode, $"Expected HTTP {status} but got {(int)response.StatusCode}: {text}");
            JsonElement info;
            try
            {
                using var doc = JsonDocument.Parse(text);
                info = doc.RootElement.GetProperty("details").EnumerateArray()
                    .Single(d => d.GetProperty("@type").GetString() == "type.googleapis.com/google.rpc.ErrorInfo").Clone();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new Xunit.Sdk.XunitException($"Expected HTTP {status} with reason {reason}, but the body is not a bloom error ({e.GetType().Name}): {text}");
            }

            Assert.Equal("bloom", info.GetProperty("domain").GetString());
            Assert.Equal(reason, info.GetProperty("reason").GetString());
            return info;
        }
    }

    /// <summary>Asserts the <c>VALIDATION_FAILED</c> error of the response names <paramref name="field"/>.</summary>
    public static async Task ExpectValidationAsync(this HttpResponseMessage response, string field)
    {
        var info = await response.ExpectErrorAsync(400, "VALIDATION_FAILED");
        Assert.Equal(field, info.GetProperty("metadata").GetProperty("field").GetString());
    }

    /// <summary>The gateway's own errors (LLD 07 §5.3) use the same JSON shape as transcoded gRPC errors, so this is <see cref="ExpectErrorAsync"/> under a name that says who answered.</summary>
    public static Task<JsonElement> ExpectGatewayErrorAsync(this HttpResponseMessage response, int status, string reason) =>
        response.ExpectErrorAsync(status, reason);
}
