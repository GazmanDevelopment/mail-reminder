using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Ollama;

namespace MailReminder.Infrastructure.Tests;

/// <summary>Scripted HTTP handler: records every request and answers from a queue (last answer repeats).</summary>
public sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _answers = new();
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _last;

    public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

    public FakeHandler Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Add((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") }));

    public FakeHandler Throw(Exception ex) => Add((_, _) => throw ex);

    public FakeHandler Delayed(TimeSpan delay, string json) =>
        Add(async (_, ct) => { await Task.Delay(delay, ct); return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }; });

    public FakeHandler Hang() => Add(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(); });

    private FakeHandler Add(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f) { _answers.Enqueue(f); return this; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
        if (_answers.Count > 0) _last = _answers.Dequeue();
        return await (_last ?? throw new InvalidOperationException("No scripted answer."))(request, ct);
    }

    public JsonNode Body(int index) => JsonNode.Parse(Requests[index].Body)!;
}

/// <summary>Answers by URL: the first route whose key is contained in the request URL wins. Records every request.</summary>
public sealed class RouterHandler : HttpMessageHandler
{
    private readonly List<(string Key, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = [];

    public List<Uri> Requests { get; } = [];
    public List<HttpRequestMessage> Messages { get; } = [];
    /// <summary>The request body of each request, in the same order as <see cref="Requests"/> (null when there was none).</summary>
    public List<string?> Bodies { get; } = [];

    public RouterHandler Json(string urlContains, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Route(urlContains, _ => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

    public RouterHandler Route(string urlContains, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Add((urlContains, respond));
        return this;
    }

    public int Count(string urlContains) => Requests.Count(u => Uri.UnescapeDataString(u.ToString()).Contains(urlContains, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.RequestUri!);
        Messages.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        foreach (var (key, respond) in _routes)
            if (url.Contains(key, StringComparison.OrdinalIgnoreCase))
                return respond(request);
        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
    }
}

public sealed class FakeTokens(string accountId = "acct") : MailReminder.Infrastructure.Graph.IAccessTokenProvider
{
    public string AccountId { get; } = accountId;
    public List<bool> Calls { get; } = [];
    public Exception? Fail { get; set; }

    public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        Calls.Add(forceRefresh);
        return Fail is null ? Task.FromResult(forceRefresh ? "token-2" : "token-1") : Task.FromException<string>(Fail);
    }
}

public sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public static class T
{
    public static OllamaOptions Ollama(Action<OllamaOptions>? tweak = null)
    {
        var o = new OllamaOptions
        {
            BaseUrl = "http://ollama.example:11434", Model = "test-model:latest", KeepAlive = "30m",
            LoadTimeout = TimeSpan.FromSeconds(5), Timeout = TimeSpan.FromSeconds(5), NumCtx = 8192, MaxInputChars = 24000,
        };
        tweak?.Invoke(o);
        return o;
    }

    public static OllamaExtractor Extractor(FakeHandler handler, Action<OllamaOptions>? tweak = null, ModelBackoff? backoff = null)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://ollama.example:11434"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var invitees = new InviteesOptions { Spouse = { Aliases = ["partner", "Sam", "support person"] } };
        return new OllamaExtractor(http, Options.Create(Ollama(tweak)), Options.Create(invitees),
            Options.Create(new WorkerOptions()), NullLogger<OllamaExtractor>.Instance, backoff);
    }

    public static MailItem Mail(string body = "Your appointment is Friday 15 January 2027 at 10:30am.", string subject = "Booking",
        string from = "reception@dentist.example", string fromName = "Bright Dental", DateTimeOffset? received = null,
        params AttachmentText[] attachments) =>
        new("corpus", "test", "m1", received ?? new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), from, fromName, subject, body, attachments, false);

    public static ExtractionInput Input(MailItem? mail = null) => new(mail ?? Mail(), new DateOnly(2026, 12, 10));

    public static string Chat(string content, string? thinking = null, long? loadNs = null)
    {
        var message = new JsonObject { ["role"] = "assistant", ["content"] = content };
        if (thinking is not null) message["thinking"] = thinking;
        var root = new JsonObject { ["model"] = "test-model:latest", ["message"] = message, ["done"] = true };
        if (loadNs is not null) root["load_duration"] = loadNs;
        return root.ToJsonString();
    }

    public const string ValidItem = """
        {"kind":"appointment","title":"Dentist: check-up","counterparty":"Bright Dental","due_date":null,"start":"2027-01-15T10:30",
         "end":null,"all_day":false,"location":"12 Example Street","amount":null,"reference":null,
         "source_date_text":"Friday 15 January 2027","invite_spouse":false,"invite_evidence":null,"confidence":0.93}
        """;

    public static string Items(params string[] items) => "{\"items\":[" + string.Join(",", items) + "]}";
}
