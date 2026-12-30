using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Gmail;

namespace MailReminder.Infrastructure.Imap;

// ---------------- the seam between the source and a real IMAP server ----------------

/// <summary>An open folder. There is no way to open one for writing: every folder is read-only.</summary>
public interface IImapFolder : IAsyncDisposable
{
    uint UidValidity { get; }
    /// <summary>The highest UID in the folder right now (0 when it is empty).</summary>
    Task<uint> HighestUidAsync(CancellationToken ct);
    /// <summary>The server's own receipt time and size of a message, fetched without downloading it. Null if the message is gone.</summary>
    Task<ImapMessageInfo?> GetInfoAsync(uint uid, CancellationToken ct);
    /// <summary>UIDs of mail delivered on or after the date (used for the first run and after a UIDVALIDITY change).</summary>
    Task<IReadOnlyList<uint>> UidsSinceAsync(DateTimeOffset since, CancellationToken ct);
    /// <summary>UIDs strictly greater than <paramref name="lastUid"/>.</summary>
    Task<IReadOnlyList<uint>> UidsAfterAsync(uint lastUid, CancellationToken ct);
    Task<MimeMessage?> GetMessageAsync(uint uid, CancellationToken ct);
}

public sealed record ImapMessageInfo(uint? Size, DateTimeOffset? InternalDate);

public interface IImapSession : IAsyncDisposable
{
    Task<IImapFolder> OpenReadOnlyAsync(string folder, CancellationToken ct);
}

public interface IImapConnector
{
    /// <exception cref="AuthenticationException">The user name or app password was refused.</exception>
    Task<IImapSession> ConnectAsync(string user, string password, CancellationToken ct);
}

// ---------------- the source ----------------

/// <summary>
/// New mail from a Gmail account over IMAP with an app password, for accounts that cannot use the API. Folders are only ever
/// opened read-only. The checkpoint per folder is "uidvalidity:lastuid". A change of UIDVALIDITY (the server renumbered the
/// folder) triggers a rescan of the last BackfillDays, and the message log, keyed by Message-ID, skips what was already handled.
/// </summary>
public sealed class ImapSource : IMailSource
{
    public const string CheckpointKind = "imap_uid";
    public const int MaxMessageIdLength = 200;
    public const uint MaxMessageBytes = 35 * 1024 * 1024;

    private readonly string _address;
    private readonly IReadOnlyList<string> _folders;
    private readonly int _backfillDays;
    private readonly IImapConnector _connector;
    private readonly ISecretProvider _secrets;
    private readonly IStateStore _store;
    private readonly Content.IPdfOcr? _ocr;
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly Dictionary<string, string> _pending = [];

    public ImapSource(string accountId, string address, IReadOnlyList<string> folders, int backfillDays, IImapConnector connector,
        ISecretProvider secrets, IStateStore store, TimeProvider clock, ILogger<ImapSource> log, Content.IPdfOcr? ocr = null)
    {
        _ocr = ocr;
        AccountId = accountId;
        _address = address;
        _folders = folders.Count > 0 ? folders : ["INBOX"];
        _backfillDays = backfillDays;
        _connector = connector;
        _secrets = secrets;
        _store = store;
        _clock = clock;
        _log = log;
    }

    public string AccountId { get; }

    public static string PasswordSecretName(string accountId) => $"imap-{accountId}.txt";

    public async IAsyncEnumerable<MailItem> GetNewMessagesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        _pending.Clear();
        var password = _secrets.Get(PasswordSecretName(AccountId));
        if (string.IsNullOrEmpty(password))
            throw new ReauthenticationRequiredException(AccountId, $"secrets/{PasswordSecretName(AccountId)} is missing or empty. Fix: create an app password and save it there (see GOOGLE-SETUP.md).");

        var saved = await LoadAsync(ct);
        IImapSession session;
        try { session = await _connector.ConnectAsync(_address, password, ct); }
        catch (AuthenticationException ex) { throw new ReauthenticationRequiredException(AccountId, "The IMAP server refused the app password. Fix: create a new app password and replace secrets/" + PasswordSecretName(AccountId) + ".", ex); }

        await using (session)
        {
            foreach (var name in _folders)
            {
                await using var folder = await session.OpenReadOnlyAsync(name, ct);
                var state = ParseState(saved.GetValueOrDefault(name));

                IReadOnlyList<uint> uids;
                uint highest;
                if (state is { } s && s.Validity == folder.UidValidity)
                {
                    uids = await folder.UidsAfterAsync(s.LastUid, ct);
                    highest = s.LastUid;
                }
                else
                {
                    if (state is not null)
                        _log.LogWarning("Account {Account}: UIDVALIDITY of {Folder} changed, rescanning the last {Days} days", AccountId, name, _backfillDays);
                    uids = await folder.UidsSinceAsync(_clock.GetUtcNow().AddDays(-_backfillDays), ct);
                    // Never store "last uid 0" after a date-bounded scan: the next run would then fetch the folder's entire history.
                    // Start from what is in the folder now, so only mail that arrives from here on is new.
                    highest = uids.Count == 0 ? await folder.HighestUidAsync(ct) : 0;
                }

                foreach (var uid in uids.Where(u => u > 0).Distinct().Order())
                {
                    highest = Math.Max(highest, uid);
                    var info = await folder.GetInfoAsync(uid, ct);
                    if (info is null) continue;   // deleted since it was listed
                    if (info.Size > MaxMessageBytes)
                    {
                        _log.LogWarning("Account {Account}: a message in {Folder} is {Mb} MB, skipped", AccountId, name, info.Size / (1024 * 1024));
                        continue;
                    }
                    var message = await folder.GetMessageAsync(uid, ct);
                    if (message is null) continue;

                    var id = MessageIdOf(message, name, folder.UidValidity, uid);
                    if (await _store.GetMessageAsync(AccountId, id, ct) is { IsFinal: true }) continue;
                    // The server's receipt time, not the sender-controlled Date header, resolves "tomorrow" and "next Tuesday".
                    var mail = MailFileLoader.FromMime(message, id, _clock.GetUtcNow().UtcDateTime, AccountId, "imap", GmailApiSource.TrustedAuthservId, _ocr);
                    yield return info.InternalDate is { } receivedByServer ? mail with { ReceivedAt = receivedByServer } : mail;
                }
                _pending[name] = $"{folder.UidValidity}:{highest}";
            }
        }
    }

    public async Task CommitCheckpointAsync(CancellationToken ct)
    {
        if (_pending.Count == 0) return;
        var all = await LoadAsync(ct);
        foreach (var (folder, value) in _pending) all[folder] = value;
        await _store.SetCheckpointAsync(AccountId, new Checkpoint(CheckpointKind, JsonSerializer.Serialize(all)), ct);
        _pending.Clear();
    }

    /// <summary>The message log key: the Message-ID header (stable across a UIDVALIDITY change), or a stand-in when there is none.</summary>
    internal static string MessageIdOf(MimeMessage message, string folder, uint validity, uint uid)
    {
        var id = message.MessageId?.Trim();
        if (string.IsNullOrEmpty(id)) return $"imap:{folder}:{validity}:{uid}";
        return id.Length <= MaxMessageIdLength ? id : "mid-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }

    internal static (uint Validity, uint LastUid)? ParseState(string? value)
    {
        if (value is null) return null;
        var parts = value.Split(':');
        return parts.Length == 2 && uint.TryParse(parts[0], out var v) && uint.TryParse(parts[1], out var u) ? (v, u) : null;
    }

    private async Task<Dictionary<string, string>> LoadAsync(CancellationToken ct)
    {
        var cp = await _store.GetCheckpointAsync(AccountId, ct);
        if (cp is not { Kind: CheckpointKind }) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(cp.Value) ?? []; }
        catch (JsonException) { return []; }
    }
}

// ---------------- the real thing, on MailKit ----------------

/// <summary>Talks to Gmail's IMAP server over TLS. Folders are opened with <see cref="FolderAccess.ReadOnly"/> and closed without expunging.</summary>
public sealed class MailKitImapConnector(string host = "imap.gmail.com", int port = 993) : IImapConnector
{
    public async Task<IImapSession> ConnectAsync(string user, string password, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = 60_000 };
        try
        {
            await client.ConnectAsync(host, port, SecureSocketOptions.SslOnConnect, ct);   // certificate checks stay on
            await client.AuthenticateAsync(user, password, ct);
            return new Session(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private sealed class Session(ImapClient client) : IImapSession
    {
        public async Task<IImapFolder> OpenReadOnlyAsync(string folder, CancellationToken ct)
        {
            var f = await client.GetFolderAsync(folder, ct);
            await f.OpenAsync(FolderAccess.ReadOnly, ct);
            return new Folder(f);
        }

        public async ValueTask DisposeAsync()
        {
            try { if (client.IsConnected) await client.DisconnectAsync(true); }
            catch (Exception ex) when (ex is IOException or ServiceNotConnectedException or ImapProtocolException) { /* already gone */ }
            client.Dispose();
        }
    }

    private sealed class Folder(IMailFolder folder) : IImapFolder
    {
        public uint UidValidity => folder.UidValidity;

        public async Task<uint> HighestUidAsync(CancellationToken ct)
        {
            if (folder.UidNext is { } next) return next.Id > 0 ? next.Id - 1 : 0;
            return (await folder.SearchAsync(SearchQuery.All, ct)).Select(u => u.Id).DefaultIfEmpty(0u).Max();
        }

        public async Task<ImapMessageInfo?> GetInfoAsync(uint uid, CancellationToken ct)
        {
            var summary = (await folder.FetchAsync([new UniqueId(uid)], MessageSummaryItems.InternalDate | MessageSummaryItems.Size, ct)).FirstOrDefault();
            return summary is null ? null : new ImapMessageInfo(summary.Size is { } sz ? (uint)Math.Min(sz, uint.MaxValue) : null, summary.InternalDate);
        }

        public async Task<IReadOnlyList<uint>> UidsSinceAsync(DateTimeOffset since, CancellationToken ct) =>
            (await folder.SearchAsync(SearchQuery.DeliveredAfter(since.UtcDateTime.Date), ct)).Select(u => u.Id).ToList();

        public async Task<IReadOnlyList<uint>> UidsAfterAsync(uint lastUid, CancellationToken ct)
        {
            if (lastUid == uint.MaxValue) return [];
            // IMAP always includes the highest existing UID in "n:*", even if it is below n, so filter again.
            var range = new UniqueIdRange(new UniqueId(lastUid + 1), UniqueId.MaxValue);
            return (await folder.SearchAsync(range, SearchQuery.All, ct)).Select(u => u.Id).Where(u => u > lastUid).ToList();
        }

        public async Task<MimeMessage?> GetMessageAsync(uint uid, CancellationToken ct)
        {
            try { return await folder.GetMessageAsync(new UniqueId(uid), ct); }
            catch (MessageNotFoundException) { return null; }
        }

        public async ValueTask DisposeAsync()
        {
            try { await folder.CloseAsync(false); }   // false: never expunge anything
            catch (Exception ex) when (ex is IOException or ServiceNotConnectedException or ImapProtocolException or InvalidOperationException) { }
        }
    }
}
