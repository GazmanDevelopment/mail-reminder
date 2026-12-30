using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MailReminder.Infrastructure.Graph;

public sealed class GraphException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = status;
}

/// <summary>
/// Minimal REST client (GET, JSON POST and, for the calendar self-test only, DELETE) for Microsoft Graph and, with another base address, the Gmail API: bearer token, one refresh on 401, Retry-After on 429/503/504,
/// and it will only ever send the token to the host it was configured for (links returned by Graph are not trusted
/// blindly). A POST is retried like a GET, which is safe for event creation because every event carries a transactionId.
/// </summary>
public sealed class GraphClient
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly IAccessTokenProvider _tokens;
    private readonly ILogger _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _service;

    public GraphClient(HttpClient http, IAccessTokenProvider tokens, ILogger<GraphClient> log, Func<TimeSpan, CancellationToken, Task>? delay = null, string serviceName = "Graph")
    {
        _service = serviceName;
        _http = http;
        _tokens = tokens;
        _log = log;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    public string AccountId => _tokens.AccountId;

    public Task<JsonDocument> GetAsync(string urlOrPath, CancellationToken ct, string? prefer = null) =>
        SendAsync(HttpMethod.Get, urlOrPath, null, ct, prefer);

    /// <summary>POSTs a JSON body and returns the parsed JSON reply (for example the created event).</summary>
    public Task<JsonDocument> PostJsonAsync(string urlOrPath, string jsonBody, CancellationToken ct, string? prefer = null) =>
        SendAsync(HttpMethod.Post, urlOrPath, jsonBody, ct, prefer);

    /// <summary>DELETE. Used only by <see cref="CalendarSelfTest"/>, to remove the one event it created (a test enforces that).</summary>
    public Task<JsonDocument> DeleteAsync(string urlOrPath, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, urlOrPath, null, ct, null);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string urlOrPath, string? jsonBody, CancellationToken ct, string? prefer)
    {
        var uri = Resolve(urlOrPath);
        var refreshed = false;

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            if (jsonBody is not null) request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");   // rebuilt each attempt
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _tokens.GetAccessTokenAsync(refreshed, ct));
            if (prefer is not null) request.Headers.TryAddWithoutValidation("Prefer", prefer);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (method == HttpMethod.Delete && response.IsSuccessStatusCode)
                return JsonDocument.Parse("{}");   // a successful DELETE has no body (204). Any other 204 still fails at the JSON parse below
            if (response.IsSuccessStatusCode)
                return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (refreshed) throw new SourceUnauthorizedException(_tokens.AccountId, $"{_service} refused the access token even after a refresh (401).");
                refreshed = true;
                _log.LogInformation("Account {Account}: 401 from {Service}, refreshing the token once", _tokens.AccountId, _service);
                continue;
            }

            if (attempt < MaxAttempts && await IsRetryableAsync(response))
            {
                var wait = RetryAfter(response, attempt);
                _log.LogWarning("{Service} returned {Status}; waiting {Seconds}s before retry {Attempt}", _service, (int)response.StatusCode, (int)wait.TotalSeconds, attempt);
                await _delay(wait, ct);
                continue;
            }

            throw new GraphException(response.StatusCode, $"{_service} returned HTTP {(int)response.StatusCode}.");
        }
    }

    /// <summary>
    /// 429, 503 and 504 are retried for every service. Gmail also reports rate limits as 403 (rateLimitExceeded, userRateLimitExceeded)
    /// and has transient 500s and 502s, so for Gmail those are retried too. Any other 403 is a real refusal.
    /// </summary>
    private async Task<bool> IsRetryableAsync(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout) return true;
        if (_service != "Gmail") return false;
        if (response.StatusCode is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        var body = await response.Content.ReadAsStringAsync();
        return body.Contains("rateLimitExceeded", StringComparison.Ordinal) || body.Contains("userRateLimitExceeded", StringComparison.Ordinal);
    }

    private Uri Resolve(string urlOrPath)
    {
        var baseUri = _http.BaseAddress ?? throw new InvalidOperationException("The Graph HttpClient has no BaseAddress.");
        var uri = Uri.TryCreate(urlOrPath, UriKind.Absolute, out var abs) ? abs : new Uri(baseUri, urlOrPath);
        if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != baseUri.Port)
            throw new InvalidOperationException($"Refusing to send the access token to a different host than the {_service} endpoint.");
        return uri;
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response, int attempt)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan wait;
        if (header?.Delta is { } delta) wait = delta;
        else if (header?.Date is { } date) wait = date - DateTimeOffset.UtcNow;
        else wait = TimeSpan.FromSeconds(5 * Math.Pow(2, attempt - 1));
        if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
        return wait > MaxWait ? MaxWait : wait;
    }
}
