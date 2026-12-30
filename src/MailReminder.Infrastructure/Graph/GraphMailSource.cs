using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MailReminder.Infrastructure.Content;

namespace MailReminder.Infrastructure.Graph;

/// <summary>
/// New mail from a personal Microsoft account through Graph delta queries, one delta link per folder.
/// The first run backfills only BackfillDays. Delta links are only stored by <see cref="CommitCheckpointAsync"/>.
/// </summary>
public sealed class GraphMailSource : IMailSource, IReplayableSource
{
    public const string CheckpointKind = "graph_delta";
    public const long MaxAttachmentBytes = 10 * 1024 * 1024;
    private const string Prefer = "IdType=\"ImmutableId\", odata.maxpagesize=50";
    private const string Select = "id,receivedDateTime,from,subject,body,hasAttachments,isDraft";

    private readonly GraphClient _graph;
    private readonly IStateStore _store;
    private readonly Content.IPdfOcr? _ocr;
    private readonly IReadOnlyList<string> _folders;
    private readonly int _backfillDays;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly Dictionary<string, string> _pending = [];
    private readonly Dictionary<string, string> _folderIds = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> WellKnownFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "inbox", "archive", "drafts", "sentitems", "deleteditems", "junkemail", "outbox", "msgfolderroot",
        "clutter", "conflicts", "conversationhistory", "scheduled", "searchfolders", "syncissues", "localfailures", "serverfailures",
    };

    private readonly string? _trustedAuthservId;

    public GraphMailSource(string accountId, IReadOnlyList<string> folders, int backfillDays, GraphClient graph, IStateStore store,
        TimeProvider clock, ILogger<GraphMailSource> log, string? trustedAuthservId = null, Content.IPdfOcr? ocr = null)
    {
        _ocr = ocr;
        _trustedAuthservId = string.IsNullOrWhiteSpace(trustedAuthservId) ? null : trustedAuthservId.Trim();
        AccountId = accountId;
        _folders = folders.Count > 0 ? folders : ["Inbox"];
        _backfillDays = backfillDays;
        _graph = graph;
        _store = store;
        _clock = clock;
        _log = log;
    }

    public string AccountId { get; }

    public async IAsyncEnumerable<MailItem> GetNewMessagesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        _pending.Clear();
        var links = await LoadLinksAsync(ct);

        foreach (var folder in _folders)
        {
            var folderId = await ResolveFolderAsync(folder, ct);
            if (folderId is null)
            {
                _log.LogError("Account {Account}: folder '{Folder}' was not found, so it is skipped. Check the name in Accounts:Microsoft:Folders.", AccountId, folder);
                continue;
            }

            var usingStoredLink = links.TryGetValue(folder, out var stored);
            var url = usingStoredLink ? stored! : InitialUrl(folderId);

            while (url is not null)
            {
                JsonDocument doc;
                try { doc = await _graph.GetAsync(url, ct, Prefer); }
                catch (GraphException ex) when (usingStoredLink && ex.StatusCode == System.Net.HttpStatusCode.Gone)
                {
                    // The delta link has expired: rescan the backfill window. Already-processed messages are skipped.
                    _log.LogWarning("Account {Account}: delta link for {Folder} expired, rescanning {Days} days", AccountId, folder, _backfillDays);
                    usingStoredLink = false;
                    url = InitialUrl(folderId);
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("value", out var value))
                        foreach (var item in value.EnumerateArray())
                        {
                            if (item.TryGetProperty("@removed", out _)) continue;
                            if (item.TryGetProperty("isDraft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                            var id = Str(item, "id");
                            if (id is null) continue;
                            if (await _store.GetMessageAsync(AccountId, id, ct) is { IsFinal: true }) continue;
                            yield return await BuildMailAsync(item, id, ct);
                        }

                    if (root.TryGetProperty("@odata.nextLink", out var next) && next.ValueKind == JsonValueKind.String) url = next.GetString();
                    else
                    {
                        if (root.TryGetProperty("@odata.deltaLink", out var delta) && delta.ValueKind == JsonValueKind.String)
                            _pending[folder] = delta.GetString()!;
                        url = null;
                    }
                }
            }
        }
    }

    /// <summary>Fetches one message by its Graph id (for `replay`). Null when it no longer exists.</summary>
    public async Task<MailItem?> GetMessageAsync(string messageId, CancellationToken ct)
    {
        try
        {
            using var doc = await _graph.GetAsync($"me/messages/{Uri.EscapeDataString(messageId)}?$select={Select}", ct, Prefer);
            return await BuildMailAsync(doc.RootElement, messageId, ct);
        }
        catch (GraphException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task CommitCheckpointAsync(CancellationToken ct)
    {
        if (_pending.Count == 0) return;
        var links = await LoadLinksAsync(ct);
        foreach (var (folder, link) in _pending) links[folder] = link;
        await _store.SetCheckpointAsync(AccountId, new Checkpoint(CheckpointKind, JsonSerializer.Serialize(links)), ct);
        _pending.Clear();
    }

    /// <summary>
    /// Turns a configured folder into something Graph accepts. Well-known names and ids pass straight through.
    /// A path such as "Inbox\Receipts" (or "Inbox/Receipts") is walked one display name at a time. Returns null if a part is missing.
    /// </summary>
    private async Task<string?> ResolveFolderAsync(string spec, CancellationToken ct)
    {
        if (_folderIds.TryGetValue(spec, out var cached)) return cached;
        var trimmed = spec.Trim();
        string? id;

        var parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 1 && (WellKnownFolders.Contains(parts[0]) || LooksLikeFolderId(parts[0])))
            id = parts[0];
        else
        {
            id = null;
            for (var i = 0; i < parts.Length; i++)
            {
                if (i == 0 && WellKnownFolders.Contains(parts[0])) { id = parts[0]; continue; }
                var parent = id is null ? "me/mailFolders" : $"me/mailFolders/{Uri.EscapeDataString(id)}/childFolders";
                id = await FindChildAsync(parent, parts[i], ct);
                if (id is null) break;
            }
        }

        if (id is not null) _folderIds[spec] = id;
        return id;
    }

    private async Task<string?> FindChildAsync(string listPath, string displayName, CancellationToken ct)
    {
        var filter = Uri.EscapeDataString($"displayName eq '{displayName.Replace("'", "''")}'");
        using var doc = await _graph.GetAsync($"{listPath}?$filter={filter}&$select=id,displayName&$top=10", ct);
        if (!doc.RootElement.TryGetProperty("value", out var value)) return null;
        foreach (var f in value.EnumerateArray())
            if (string.Equals(Str(f, "displayName"), displayName, StringComparison.OrdinalIgnoreCase)) return Str(f, "id");
        return null;
    }

    private static bool LooksLikeFolderId(string s) => s.Length >= 40 && !s.Any(c => c is ' ' or '\\' or '/');

    private string InitialUrl(string folder)
    {
        var since = _clock.GetUtcNow().AddDays(-_backfillDays).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return $"me/mailFolders/{Uri.EscapeDataString(folder)}/messages/delta?$select={Select}&$filter=receivedDateTime%20ge%20{since}";
    }

    private async Task<Dictionary<string, string>> LoadLinksAsync(CancellationToken ct)
    {
        var cp = await _store.GetCheckpointAsync(AccountId, ct);
        if (cp is not { Kind: CheckpointKind }) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(cp.Value) ?? []; }
        catch (JsonException) { return []; }
    }

    private async Task<MailItem> BuildMailAsync(JsonElement item, string id, CancellationToken ct)
    {
        var from = item.TryGetProperty("from", out var f) && f.TryGetProperty("emailAddress", out var ea) ? ea : default;
        var address = from.ValueKind == JsonValueKind.Object ? Str(from, "address") ?? "" : "";
        var name = from.ValueKind == JsonValueKind.Object ? Str(from, "name") : null;

        var text = "";
        if (item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            var content = Str(body, "content") ?? "";
            text = string.Equals(Str(body, "contentType"), "html", StringComparison.OrdinalIgnoreCase) ? HtmlToText.Convert(content) : content;
        }

        var hasCalendar = (Str(item, "@odata.type") ?? "").Contains("eventMessage", StringComparison.OrdinalIgnoreCase);
        var attachments = new List<AttachmentText>();
        if (item.TryGetProperty("hasAttachments", out var ha) && ha.ValueKind == JsonValueKind.True)
            hasCalendar |= await ReadAttachmentsAsync(id, attachments, ct);

        var received = DateTimeOffset.TryParse(Str(item, "receivedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r)
            ? r : _clock.GetUtcNow();

        return new MailItem(AccountId, "graph", id, received, address, string.IsNullOrWhiteSpace(name) ? null : name,
            Str(item, "subject") ?? "", text, attachments, hasCalendar, await SenderAuthenticatedAsync(id, address, ct));
    }

    /// <summary>Returns true when an attachment shows the message is a calendar invite. PDF text is added to <paramref name="into"/>.</summary>
    private async Task<bool> ReadAttachmentsAsync(string messageId, List<AttachmentText> into, CancellationToken ct)
    {
        var calendar = false;
        var ocr = _ocr?.ForMessage();   // one budget of scanned files per message
        JsonDocument list;
        try { list = await _graph.GetAsync($"me/messages/{Uri.EscapeDataString(messageId)}/attachments?$select=id,name,contentType,size", ct); }
        catch (GraphException ex)
        {
            // One unreadable attachment list must not stall the whole account: carry on with the message body.
            _log.LogWarning("Account {Account}: attachments of {Id} unavailable (HTTP {Status}); using the body only", AccountId, Ids.Short(messageId), (int)ex.StatusCode);
            return false;
        }
        using var _ = list;
        if (!list.RootElement.TryGetProperty("value", out var value)) return false;

        foreach (var a in value.EnumerateArray())
        {
            var name = Str(a, "name") ?? "";
            var type = (Str(a, "contentType") ?? "").ToLowerInvariant();
            if (type.Contains("calendar") || name.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)) { calendar = true; continue; }

            var isPdf = type == "application/pdf" || name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
            var size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var n) ? n : long.MaxValue;
            var attId = Str(a, "id");
            if (!isPdf || attId is null || size > MaxAttachmentBytes) continue;

            JsonDocument one;
            try { one = await _graph.GetAsync($"me/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attId)}", ct); }
            catch (GraphException ex)
            {
                _log.LogWarning("Account {Account}: an attachment of {Id} could not be read (HTTP {Status})", AccountId, Ids.Short(messageId), (int)ex.StatusCode);
                continue;
            }
            using var __ = one;
            if (Str(one.RootElement, "contentBytes") is not { } b64) continue;
            string pdfText;
            try { pdfText = PdfText.Extract(Convert.FromBase64String(b64), ocr); }
            catch (FormatException) { continue; }
            if (pdfText.Length > 0) into.Add(new AttachmentText(name, pdfText));
        }
        return calendar;
    }

    /// <summary>The SPF/DKIM/DMARC verdict from the message headers: true passed, false failed, null unknown.</summary>
    private async Task<bool?> SenderAuthenticatedAsync(string messageId, string? fromAddress, CancellationToken ct)
    {
        try
        {
            using var doc = await _graph.GetAsync($"me/messages/{Uri.EscapeDataString(messageId)}?$select=internetMessageHeaders", ct);
            if (!doc.RootElement.TryGetProperty("internetMessageHeaders", out var headers) || headers.ValueKind != JsonValueKind.Array) return null;
            var values = headers.EnumerateArray()
                .Where(h => string.Equals(Str(h, "name"), "Authentication-Results", StringComparison.OrdinalIgnoreCase))
                .Select(h => Str(h, "value") ?? "").ToList();
            return AuthenticationResults.FromTopmost(values, _trustedAuthservId, fromAddress);   // headers arrive in message order, newest first
        }
        catch (GraphException)
        {
            return null;   // unknown, never "authenticated"
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
