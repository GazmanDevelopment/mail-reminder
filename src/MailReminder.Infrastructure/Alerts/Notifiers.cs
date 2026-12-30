using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Infrastructure.Alerts;

/// <summary>Used when no ntfy server is configured: alerts go to the log only.</summary>
public sealed class LogOnlyNotifier(ILogger<LogOnlyNotifier> log) : IAlertNotifier
{
    public Task SendAsync(string title, string message, AlertPriority priority, CancellationToken ct)
    {
        log.LogWarning("ALERT (no ntfy configured) [{Priority}] {Title}: {Message}", priority, title, message);
        return Task.CompletedTask;
    }
}

/// <summary>Posts to an ntfy topic. The access token, if any, is read from the secrets folder.</summary>
public sealed class NtfyNotifier(HttpClient http, IOptions<AlertsOptions> options, ISecretProvider secrets, ILogger<NtfyNotifier> log) : IAlertNotifier
{
    public const string TokenSecret = "ntfy-token.txt";

    public async Task SendAsync(string title, string message, AlertPriority priority, CancellationToken ct)
    {
        var o = options.Value;
        var url = new Uri(new Uri(o.NtfyUrl.TrimEnd('/') + "/"), Uri.EscapeDataString(o.Topic));

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(message, Encoding.UTF8, "text/plain") };
        request.Headers.TryAddWithoutValidation("Title", AsciiOnly(title));
        request.Headers.TryAddWithoutValidation("Priority", priority switch { AlertPriority.High => "high", AlertPriority.Low => "low", _ => "default" });
        request.Headers.TryAddWithoutValidation("Tags", "email");
        if (secrets.Get(TokenSecret) is { Length: > 0 } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // Thrown, so the caller knows the alert was not delivered: the cycle runner then retries it next cycle (its cooldown only
            // starts after a delivered alert) and the daily digest is not marked as sent.
            log.LogWarning("ntfy returned HTTP {Status}", (int)response.StatusCode);
            throw new HttpRequestException($"ntfy returned HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }
    }

    private static string AsciiOnly(string s) => new(s.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
}
