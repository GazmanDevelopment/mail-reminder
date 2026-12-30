using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MimeKit;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure.Gmail;

/// <summary>
/// New mail from a Gmail account through the Gmail API with the read-only scope. Incremental sync uses history.list from the
/// stored historyId. With no checkpoint, or when Google has expired the historyId (HTTP 404), it lists the last BackfillDays and
/// relies on the message log to skip anything already handled. The new historyId is stored only by <see cref="CommitCheckpointAsync"/>.
/// </summary>
public sealed class GmailApiSource : IMailSource, IReplayableSource
{
    public const string CheckpointKind = "gmail_history";
    public const long MaxRawBytes = 35 * 1024 * 1024;
    public const int MaxListPages = 50;
    /// <summary>Gmail stamps the receiving server's verdict with this authentication server id. Other Authentication-Results headers are the sender's own and are ignored.</summary>
    public const string TrustedAuthservId = "mx.google.com";

    private readonly string _address;
    private readonly IReadOnlyList<string> _labels;
    private readonly int _backfillDays;
    private readonly GraphClient _api;
    private readonly IStateStore _store;
    private readonly Content.IPdfOcr? _ocr;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private string? _pendingHistoryId;
    private bool _accountVerified;
    private IReadOnlyList<string>? _labelIds;   // _labels with names resolved to Gmail label ids

    private static readonly HashSet<string> SystemLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "INBOX", "SPAM", "TRASH", "UNREAD", "STARRED", "IMPORTANT", "SENT", "DRAFT", "CHAT",
        "CATEGORY_PERSONAL", "CATEGORY_SOCIAL", "CATEGORY_PROMOTIONS", "CATEGORY_UPDATES", "CATEGORY_FORUMS",
    };

    public GmailApiSource(string accountId, string address, IReadOnlyList<string> labels, int backfillDays, GraphClient api,
        IStateStore store, TimeProvider clock, ILogger<GmailApiSource> log, Content.IPdfOcr? ocr = null)
    {
        _ocr = ocr;
        AccountId = accountId;
        _address = address;
        _labels = labels.Count > 0 ? labels : ["INBOX"];
        _backfillDays = backfillDays;
        _api = api;
        _store = store;
        _clock = clock;
        _log = log;
    }

    public string AccountId { get; }

    public async IAsyncEnumerable<MailItem> GetNewMessagesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        _pendingHistoryId = null;
        var profile = await GetProfileAsync(ct);
        VerifyAccount(profile.Email);
        await ResolveLabelsAsync(ct);

        var checkpoint = await _store.GetCheckpointAsync(AccountId, ct);
        (IReadOnlyList<string> Ids, string HistoryId)? incremental = null;
        if (checkpoint is { Kind: CheckpointKind } && !string.IsNullOrWhiteSpace(checkpoint.Value))
        {
            incremental = await TryHistoryAsync(checkpoint.Value, ct);
            if (incremental is null)
                _log.LogWarning("Account {Account}: the stored historyId has expired, rescanning the last {Days} days", AccountId, _backfillDays);
        }

        var (ids, newHistoryId) = incremental ?? (await ListRecentAsync(ct), profile.HistoryId);   // the historyId is read BEFORE listing, so nothing is missed
        _pendingHistoryId = newHistoryId;

        foreach (var id in ids)
        {
            if (await _store.GetMessageAsync(AccountId, id, ct) is { IsFinal: true }) continue;
            var mail = await FetchAsync(id, applyLabelFilter: true, ct);
            if (mail is not null) yield return mail;
        }
    }

    public async Task CommitCheckpointAsync(CancellationToken ct)
    {
        if (_pendingHistoryId is null) return;
        await _store.SetCheckpointAsync(AccountId, new Checkpoint(CheckpointKind, _pendingHistoryId), ct);
        _pendingHistoryId = null;
    }

    /// <summary>Fetches one message by its Gmail id (for `replay`), ignoring the label filter. Null when it no longer exists.</summary>
    public Task<MailItem?> GetMessageAsync(string messageId, CancellationToken ct) => FetchAsync(messageId, applyLabelFilter: false, ct);

    // ---------------- API calls ----------------

    private async Task<(string Email, string HistoryId)> GetProfileAsync(CancellationToken ct)
    {
        using var doc = await _api.GetAsync("users/me/profile", ct);
        var root = doc.RootElement;
        return (Str(root, "emailAddress") ?? "", HistoryIdOf(root) ?? throw new InvalidOperationException("Gmail returned no historyId."));
    }

    private void VerifyAccount(string email)
    {
        if (_accountVerified) return;
        if (!string.Equals(email, _address, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The Google sign-in for '{AccountId}' belongs to a different mailbox than the configured address. Sign in again with the right account.");
        _accountVerified = true;
    }

    private async Task<(IReadOnlyList<string> Ids, string HistoryId)?> TryHistoryAsync(string startHistoryId, CancellationToken ct)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var latest = startHistoryId;
        string? page = null;

        for (var i = 0; i < MaxListPages; i++)
        {
            // labelAdded as well as messageAdded: a message moved into a watched label later (out of Spam, or by a filter) is not "added".
            var url = $"users/me/history?startHistoryId={Uri.EscapeDataString(startHistoryId)}&historyTypes=messageAdded&historyTypes=labelAdded&maxResults=500"
                    + (page is null ? "" : $"&pageToken={Uri.EscapeDataString(page)}");
            JsonDocument doc;
            try { doc = await _api.GetAsync(url, ct); }
            catch (GraphException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }   // the historyId is too old

            using (doc)
            {
                var root = doc.RootElement;
                if (HistoryIdOf(root) is { } h) latest = h;
                if (root.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array)
                    foreach (var entry in history.EnumerateArray())
                    {
                        if (entry.TryGetProperty("messagesAdded", out var added) && added.ValueKind == JsonValueKind.Array)
                            foreach (var a in added.EnumerateArray())
                                if (a.TryGetProperty("message", out var m) && Str(m, "id") is { } id && MatchesLabels(m) && seen.Add(id))
                                    ids.Add(id);
                        if (entry.TryGetProperty("labelsAdded", out var relabelled) && relabelled.ValueKind == JsonValueKind.Array)
                            foreach (var a in relabelled.EnumerateArray())
                                if (a.TryGetProperty("message", out var m) && Str(m, "id") is { } id && AddedLabelsMatch(a) && seen.Add(id))
                                    ids.Add(id);
                    }
                page = Str(root, "nextPageToken");
            }
            if (page is null) return (ids, latest);
        }
        throw new InvalidOperationException($"Gmail history had more than {MaxListPages} pages in one cycle.");
    }

    private async Task<IReadOnlyList<string>> ListRecentAsync(CancellationToken ct)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in _labelIds!)
        {
            string? page = null;
            for (var i = 0; i < MaxListPages; i++)
            {
                var url = $"users/me/messages?q={Uri.EscapeDataString($"newer_than:{_backfillDays}d")}&labelIds={Uri.EscapeDataString(label)}&maxResults=100"
                        + (page is null ? "" : $"&pageToken={Uri.EscapeDataString(page)}");
                using var doc = await _api.GetAsync(url, ct);
                if (doc.RootElement.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                    foreach (var m in messages.EnumerateArray())
                        if (Str(m, "id") is { } id && seen.Add(id)) ids.Add(id);
                page = Str(doc.RootElement, "nextPageToken");
                if (page is null) break;
            }
        }
        ids.Reverse();   // the API lists newest first; process oldest first
        return ids;
    }

    private async Task<MailItem?> FetchAsync(string id, bool applyLabelFilter, CancellationToken ct)
    {
        JsonDocument doc;
        try { doc = await _api.GetAsync($"users/me/messages/{Uri.EscapeDataString(id)}?format=raw", ct); }
        catch (GraphException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }   // deleted since

        using (doc)
        {
            var root = doc.RootElement;
            if (applyLabelFilter && !MatchesLabels(root)) return null;
            if (root.TryGetProperty("sizeEstimate", out var size) && size.TryGetInt64(out var bytes) && bytes > MaxRawBytes)
            {
                _log.LogWarning("Account {Account}: message {Id} is {Mb} MB, skipped", AccountId, Ids.Short(id), bytes / (1024 * 1024));
                return null;
            }
            var raw = Str(root, "raw");
            if (raw is null) return null;

            MimeMessage message;
            try { message = MimeMessage.Load(new MemoryStream(DecodeBase64Url(raw))); }
            catch (Exception ex) when (ex is FormatException or ParseException or IOException)
            {
                _log.LogWarning("Account {Account}: message {Id} could not be parsed ({Type})", AccountId, Ids.Short(id), ex.GetType().Name);
                return null;
            }

            var received = long.TryParse(Str(root, "internalDate"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : _clock.GetUtcNow();
            var mail = MailFileLoader.FromMime(message, id, received.UtcDateTime, AccountId, "gmail", TrustedAuthservId, _ocr);
            return mail with { ReceivedAt = received };
        }
    }

    // ---------------- helpers ----------------

    private bool MatchesLabels(JsonElement message)
    {
        // A message with no label list is fetched and judged on its own labels.
        if (!message.TryGetProperty("labelIds", out var labels) || labels.ValueKind != JsonValueKind.Array) return true;
        foreach (var l in labels.EnumerateArray())
            if (l.ValueKind == JsonValueKind.String && _labelIds!.Contains(l.GetString()!, StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>For a labelAdded entry: true when one of the labels that was just added is a watched one.</summary>
    private bool AddedLabelsMatch(JsonElement entry)
    {
        if (!entry.TryGetProperty("labelIds", out var added) || added.ValueKind != JsonValueKind.Array) return false;
        foreach (var l in added.EnumerateArray())
            if (l.ValueKind == JsonValueKind.String && _labelIds!.Contains(l.GetString()!, StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// The configured labels may be system ids ("INBOX"), user label ids ("Label_123") or user label names ("Receipts").
    /// Names are looked up once through users/me/labels. An unknown name is an error, not a silently empty result.
    /// </summary>
    private async Task ResolveLabelsAsync(CancellationToken ct)
    {
        if (_labelIds is not null) return;
        var resolved = new List<string>();
        Dictionary<string, string>? byName = null;
        foreach (var label in _labels)
        {
            if (SystemLabels.Contains(label) || System.Text.RegularExpressions.Regex.IsMatch(label, @"^Label_\d+$"))
            {
                resolved.Add(SystemLabels.Contains(label) ? label.ToUpperInvariant() : label);
                continue;
            }
            if (byName is null)
            {
                byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using var doc = await _api.GetAsync("users/me/labels", ct);
                if (doc.RootElement.TryGetProperty("labels", out var all) && all.ValueKind == JsonValueKind.Array)
                    foreach (var l in all.EnumerateArray())
                        if (Str(l, "name") is { } n && Str(l, "id") is { } i) byName.TryAdd(n, i);
            }
            if (!byName.TryGetValue(label, out var id))
                throw new InvalidOperationException($"Gmail label '{label}' was not found on '{AccountId}'. Use its exact name, or an id such as INBOX or Label_123.");
            resolved.Add(id);
        }
        _labelIds = resolved;
    }

    internal static byte[] DecodeBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
        return Convert.FromBase64String(b);
    }

    private static string? HistoryIdOf(JsonElement root) =>
        root.TryGetProperty("historyId", out var h) ? h.ValueKind switch { JsonValueKind.String => h.GetString(), JsonValueKind.Number => h.GetRawText(), _ => null } : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
