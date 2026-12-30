using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace MailReminder.Infrastructure.Ollama;

/// <summary>
/// Text in, JSON out. No tools, no credentials, no addresses: the model only sees the email text and
/// returns items that the deterministic validator then checks.
/// </summary>
public sealed class OllamaExtractor : IExtractor, IModelHost
{
    private readonly HttpClient _http;
    private readonly OllamaOptions _o;
    private readonly IReadOnlyList<string> _spouseAliases;
    private readonly TimeZoneInfo _tz;
    private readonly ILogger<OllamaExtractor> _log;
    private readonly ResiliencePipeline _pipeline;
    private readonly JsonNode _schema;

    private readonly ModelBackoff? _backoff;

    public OllamaExtractor(HttpClient http, IOptions<OllamaOptions> ollama, IOptions<InviteesOptions> invitees,
        IOptions<WorkerOptions> worker, ILogger<OllamaExtractor> log, ModelBackoff? backoff = null)
    {
        _http = http;
        _backoff = backoff;
        _o = ollama.Value;
        _spouseAliases = invitees.Value.Spouse.Aliases;
        _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);
        _log = log;
        _schema = JsonNode.Parse(OllamaPrompt.Schema)!;

        // One retry, only for unparseable replies. The timeout applies to each attempt.
        _pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = 1,
                Delay = TimeSpan.Zero,
                UseJitter = false,
                ShouldHandle = new PredicateBuilder().Handle<ExtractionParseException>(),
            })
            .AddTimeout(_o.Timeout)
            .Build();
    }

    // ---------------- model checks ----------------

    public async Task EnsureModelInstalledAsync(CancellationToken ct)
    {
        string body;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_o.Timeout);
        try
        {
            using var resp = await _http.GetAsync("api/tags", cts.Token);
            if (!resp.IsSuccessStatusCode) throw new OllamaUnavailableException($"GET /api/tags returned HTTP {(int)resp.StatusCode}.");
            body = await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (HttpRequestException ex) { throw new OllamaUnavailableException("Cannot reach Ollama.", ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OllamaUnavailableException($"Ollama did not answer the model list within {_o.Timeout}.");
        }

        var installed = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                foreach (var m in models.EnumerateArray())
                    foreach (var field in new[] { "name", "model" })
                        if (m.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String) installed.Add(v.GetString()!);
        }
        catch (JsonException ex) { throw new OllamaUnavailableException("Ollama returned an unreadable model list.", ex); }

        var wanted = _o.Model.Contains(':') ? _o.Model : _o.Model + ":latest";
        if (!installed.Contains(wanted, StringComparer.Ordinal))
            throw new ModelNotInstalledException(_o.Model, installed.Distinct().Order().ToList());
    }

    /// <summary>
    /// With Ollama.YieldToOtherModels on, asks Ollama what is loaded (GET /api/ps) and throws <see cref="ModelHeldBackException"/> when another
    /// model is loaded and ours is not, so the cycle waits instead of pushing that model out. After YieldMaxCycles cycles in a row it lets the
    /// load go ahead. If Ollama cannot be asked, or answers something unreadable, there is no information and it carries on as it always did.
    /// </summary>
    public async Task YieldIfBusyAsync(CancellationToken ct)
    {
        if (!_o.YieldToOtherModels || _backoff is null) return;

        List<LoadedModel>? loaded;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(_o.Timeout);
            try
            {
                using var resp = await _http.GetAsync("api/ps", cts.Token);
                loaded = resp.IsSuccessStatusCode ? ParseLoaded(await resp.Content.ReadAsStringAsync(cts.Token)) : null;
            }
            catch (HttpRequestException) { loaded = null; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { loaded = null; }
        }
        if (loaded is null)
        {
            _log.LogWarning("Could not ask Ollama which models are loaded (GET /api/ps), so the model is loaded as usual.");
            return;
        }

        var ours = loaded.FirstOrDefault(m => ModelBackoff.SameModel(m.Name, _o.Model));
        var others = loaded.Where(m => !ModelBackoff.SameModel(m.Name, _o.Model)).Select(m => m.Name).Distinct().ToList();
        if (ours is { ContextLength: { } ctx } && ctx != _o.NumCtx)
            _log.LogDebug("Model {Model} is loaded with a context of {Loaded}, but this app asks for {Wanted}. If that is not just how this Ollama reports it, another app using the same model with a different context may be making the two reload it.", _o.Model, ctx, _o.NumCtx);

        switch (_backoff.Judge(ours is not null, others.Count, _o.YieldMaxCycles))
        {
            case BackoffVerdict.Hold:
                throw new ModelHeldBackException(
                    $"Ollama has {string.Join(", ", others)} loaded, so this cycle waits for it to unload " +
                    $"(held back {_backoff.ConsecutiveHeldBack} of {(_o.YieldMaxCycles == 0 ? "no limit" : _o.YieldMaxCycles.ToString(System.Globalization.CultureInfo.InvariantCulture))} cycles)");
            case BackoffVerdict.Force:
                _log.LogWarning("Ollama still has {Others} loaded after {Cycles} cycles, so the model is loaded anyway, which may push it out.", string.Join(", ", others), _o.YieldMaxCycles);
                break;
        }
    }

    internal sealed record LoadedModel(string Name, int? ContextLength);

    /// <summary>The models in a GET /api/ps reply. Null when the reply is not the expected shape.</summary>
    internal static List<LoadedModel>? ParseLoaded(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("models", out var models)) return null;
            if (models.ValueKind == JsonValueKind.Null) return [];
            if (models.ValueKind != JsonValueKind.Array) return null;
            var result = new List<LoadedModel>();
            foreach (var m in models.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var name = Str(m, "name") ?? Str(m, "model");
                if (string.IsNullOrWhiteSpace(name)) continue;
                int? ctx = m.TryGetProperty("context_length", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : null;
                result.Add(new LoadedModel(name!, ctx));
            }
            return result;
        }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    /// <summary>A chat request with no messages makes Ollama load the model. Waits up to LoadTimeout.</summary>
    public async Task<TimeSpan> WarmAsync(CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["model"] = _o.Model,
            ["keep_alive"] = _o.KeepAlive,
            ["stream"] = false,
            // Same context size as extraction requests: Ollama reloads a model when num_ctx changes.
            ["options"] = new JsonObject { ["temperature"] = _o.Temperature, ["num_ctx"] = _o.NumCtx },
        };
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_o.LoadTimeout);
        try
        {
            using var resp = await Post(request, cts.Token);
            if (!resp.IsSuccessStatusCode) throw new OllamaUnavailableException($"Loading the model returned HTTP {(int)resp.StatusCode}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OllamaUnavailableException($"The model did not load within {_o.LoadTimeout}.");
        }
        catch (HttpRequestException ex) { throw new OllamaUnavailableException("Cannot reach Ollama.", ex); }
        _log.LogInformation("Model {Model} loaded in {Elapsed}", _o.Model, sw.Elapsed);
        return sw.Elapsed;
    }

    // ---------------- extraction ----------------

    public async Task<ExtractionResult> ExtractAsync(ExtractionInput input, CancellationToken ct)
    {
        var request = BuildRequest(input);
        var sw = Stopwatch.StartNew();
        try
        {
            return await _pipeline.ExecuteAsync(async token =>
            {
                using var resp = await Post(request, token);
                if (!resp.IsSuccessStatusCode) throw ChatFailure((int)resp.StatusCode);
                var raw = await resp.Content.ReadAsStringAsync(token);
                var (content, load) = ReadReply(raw);
                var items = ExtractionParser.Parse(content);
                return new ExtractionResult(items, _o.Model, OllamaPrompt.Version, content, new ExtractionTiming(sw.Elapsed, load));
            }, ct);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new OllamaUnavailableException($"Ollama did not answer within {_o.Timeout}.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new OllamaUnavailableException("Cannot reach Ollama.", ex);
        }
    }

    /// <summary>
    /// A 400, 413 or 422 means Ollama rejected this particular request, so the message is marked Error and can be parked.
    /// Everything else (5xx, 404, 408, 429) looks like the service being unwell: messages stay pending instead.
    /// </summary>
    internal static Exception ChatFailure(int status) => status is 400 or 413 or 422
        ? new ExtractionParseException($"Ollama rejected the request (HTTP {status}).")
        : new OllamaUnavailableException($"POST /api/chat returned HTTP {status}.");

    internal JsonObject BuildRequest(ExtractionInput input)
    {
        var received = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(input.Mail.ReceivedAt, _tz).DateTime);
        return new JsonObject
        {
            ["model"] = _o.Model,
            ["stream"] = false,
            ["think"] = false,   // always off; config validation rejects Think=true
            ["keep_alive"] = _o.KeepAlive,
            ["format"] = _schema.DeepClone(),
            ["options"] = new JsonObject { ["temperature"] = _o.Temperature, ["num_ctx"] = _o.NumCtx },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = OllamaPrompt.BuildSystemPrompt(input.Today, received, _spouseAliases) },
                new JsonObject { ["role"] = "user", ["content"] = OllamaPrompt.BuildUserMessage(input.Mail, _o.MaxInputChars) },
            },
        };
    }

    private Task<HttpResponseMessage> Post(JsonObject body, CancellationToken ct) =>
        _http.PostAsync("api/chat", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), ct);

    /// <summary>Pulls the content out of Ollama's reply. An empty thinking block is ignored; a non-empty one is rejected.</summary>
    internal static (string Content, TimeSpan? Load) ReadReply(string raw)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch (JsonException ex) { throw new ExtractionParseException("Ollama's reply is not valid JSON.", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                throw new ExtractionParseException("Ollama's reply has no message.");

            if (message.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(thinking.GetString()))
                throw new ThinkingContentException();

            if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                throw new ExtractionParseException("Ollama's reply has no content.");
            var text = content.GetString()!;
            if (text.Contains("<think>", StringComparison.OrdinalIgnoreCase)) throw new ThinkingContentException();

            TimeSpan? load = root.TryGetProperty("load_duration", out var ld) && ld.ValueKind == JsonValueKind.Number && ld.TryGetInt64(out var ns)
                ? TimeSpan.FromTicks(ns / 100) : null;
            return (text, load);
        }
    }
}
