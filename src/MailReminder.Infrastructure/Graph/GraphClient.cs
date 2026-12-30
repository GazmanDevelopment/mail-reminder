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
/// Minimal Microsoft Graph GET client: bearer token, one refresh on 401, Retry-After on 429/503/504, and it will
/// only ever send the token to the host it was configured for (links returned by Graph are not trusted blindly).
/// </summary>
public sealed class GraphClient
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly IAccessTokenProvider _tokens;
    private readonly ILogger _log;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public GraphClient(HttpClient http, IAccessTokenProvider tokens, ILogger<GraphClient> log, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _tokens = tokens;
        _log = log;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    public async Task<JsonDocument> GetAsync(string urlOrPath, CancellationToken ct, string? prefer = null)
    {
        var uri = Resolve(urlOrPath);
        var refreshed = false;

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _tokens.GetAccessTokenAsync(refreshed, ct));
            if (prefer is not null) request.Headers.TryAddWithoutValidation("Prefer", prefer);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.IsSuccessStatusCode)
                return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (refreshed) throw new SourceUnauthorizedException(_tokens.AccountId, "Microsoft Graph refused the access token even after a refresh (401).");
                refreshed = true;
                _log.LogInformation("Account {Account}: 401 from Graph, refreshing the token once", _tokens.AccountId);
                continue;
            }

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout && attempt < MaxAttempts)
            {
                var wait = RetryAfter(response, attempt);
                _log.LogWarning("Graph returned {Status}; waiting {Seconds}s before retry {Attempt}", (int)response.StatusCode, (int)wait.TotalSeconds, attempt);
                await _delay(wait, ct);
                continue;
            }

            throw new GraphException(response.StatusCode, $"Graph returned HTTP {(int)response.StatusCode}.");
        }
    }

    private Uri Resolve(string urlOrPath)
    {
        var baseUri = _http.BaseAddress ?? throw new InvalidOperationException("The Graph HttpClient has no BaseAddress.");
        var uri = Uri.TryCreate(urlOrPath, UriKind.Absolute, out var abs) ? abs : new Uri(baseUri, urlOrPath);
        if (!string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            || uri.Port != baseUri.Port)
            throw new InvalidOperationException("Refusing to send the access token to a different host than the Graph endpoint.");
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
