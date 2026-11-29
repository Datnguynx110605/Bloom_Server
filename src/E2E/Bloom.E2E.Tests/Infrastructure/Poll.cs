using System.Diagnostics;
using System.Text.Json;

namespace Bloom.E2E.Tests;

public static class Poll
{
    /// <summary>
    /// Probes every 250 ms until <paramref name="done"/> accepts the value (default limit 30 s) and returns it. Messages are eventually
    /// consistent, so a test awaits them here instead of sleeping. The timeout failure names <paramref name="what"/> and the last value seen.
    /// </summary>
    public static async Task<T> UntilAsync<T>(Func<Task<T>> probe, Func<T, bool> done, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var value = await probe();
            if (done(value)) return value;
            if (clock.Elapsed >= limit) Assert.Fail($"Timed out after {limit.TotalSeconds:0.##} s waiting for: {what}. Last value: {Describe(value)}");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }

    private static string Describe<T>(T value) => value is JsonElement json ? json.GetRawText() : value?.ToString() ?? "null";
}
