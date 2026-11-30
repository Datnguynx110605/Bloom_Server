using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bloom.E2E.Tests;

/// <summary>An email caught by the stack's Mailpit (the notification service sends over SMTP; the body is the plain text part).</summary>
public sealed partial record MailpitMessage(string Subject, string Text, string Html)
{
    /// <summary>The six-digit code of a verification email.</summary>
    public string ExtractCode()
    {
        var match = SixDigits().Match(Text);
        if (!match.Success) match = SixDigits().Match(Html);
        Assert.True(match.Success, $"No six-digit code in the email '{Subject}': {Text}");
        return match.Value;
    }

    /// <summary>The first link whose URL contains <paramref name="pathContains"/> (for example <c>/staff/invitation</c>).</summary>
    public Uri ExtractLink(string pathContains)
    {
        var link = Links().Matches(Text + "\n" + WebUtility.HtmlDecode(Html))
            .Select(m => m.Value.TrimEnd('.', ',', ')'))
            .FirstOrDefault(l => l.Contains(pathContains, StringComparison.Ordinal));
        Assert.True(link is not null, $"No link containing '{pathContains}' in the email '{Subject}': {Text}");
        return new Uri(link!);
    }

    [GeneratedRegex(@"(?<!\d)\d{6}(?!\d)")]
    private static partial Regex SixDigits();

    [GeneratedRegex(@"https?://[^\s""'<>]+")]
    private static partial Regex Links();
}

public static class Mailpit
{
    private static readonly HttpClient Http = new() { BaseAddress = Stack.Mailpit };

    /// <summary>Waits (default 30 s) for the newest email to <paramref name="to"/> whose subject contains <paramref name="subjectContains"/>.</summary>
    public static async Task<MailpitMessage> WaitForAsync(string to, string subjectContains, TimeSpan? timeout = null)
    {
        var query = Uri.EscapeDataString($"to:\"{to}\" subject:\"{subjectContains}\"");
        var id = await Poll.UntilAsync(
            async () =>
            {
                var found = await Http.GetFromJsonAsync<JsonElement>($"/api/v1/search?query={query}", TestContext.Current.CancellationToken);
                var messages = found.GetProperty("messages");
                return messages.GetArrayLength() == 0 ? null : messages[0].GetProperty("ID").GetString();
            },
            id => id is not null,
            $"an email to {to} with a subject containing '{subjectContains}'",
            timeout);
        var message = await Http.GetFromJsonAsync<JsonElement>($"/api/v1/message/{id}", TestContext.Current.CancellationToken);
        return new MailpitMessage(message.GetProperty("Subject").GetString()!, message.GetProperty("Text").GetString() ?? "", message.GetProperty("HTML").GetString() ?? "");
    }
}
