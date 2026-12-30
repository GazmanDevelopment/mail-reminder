using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using System.Text.Json;
using MailReminder.Infrastructure.Imap;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure.Tests;

public class ImapSourceTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private readonly SqliteStateStore _store;

    public ImapSourceTests()
    {
        _store = new SqliteStateStore(_dir.File("s.db"), _clock);
        _store.MigrateAsync(default).GetAwaiter().GetResult();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    // ---------------- fakes ----------------

    private sealed class FakeFolder(uint validity, Dictionary<uint, MimeMessage?> messages, FakeServer server, string name) : IImapFolder
    {
        public uint UidValidity => validity;

        public Task<IReadOnlyList<uint>> UidsSinceAsync(DateTimeOffset since, CancellationToken ct)
        {
            server.SinceCalls.Add((name, since));
            return Task.FromResult<IReadOnlyList<uint>>(server.Window?.ToList() ?? messages.Keys.ToList());   // Window: what a date search would return
        }

        public Task<uint> HighestUidAsync(CancellationToken ct) => Task.FromResult(messages.Keys.DefaultIfEmpty(0u).Max());

        public Task<ImapMessageInfo?> GetInfoAsync(uint uid, CancellationToken ct)
        {
            if (!messages.TryGetValue(uid, out var m) || m is null) return Task.FromResult<ImapMessageInfo?>(null);
            return Task.FromResult<ImapMessageInfo?>(server.Info.GetValueOrDefault(uid) ?? new ImapMessageInfo(1000, null));
        }

        public Task<IReadOnlyList<uint>> UidsAfterAsync(uint lastUid, CancellationToken ct)
        {
            server.AfterCalls.Add((name, lastUid));
            return Task.FromResult<IReadOnlyList<uint>>(messages.Keys.Where(u => u > lastUid).ToList());
        }

        public Task<MimeMessage?> GetMessageAsync(uint uid, CancellationToken ct) { server.Fetched.Add(uid); return Task.FromResult(messages.GetValueOrDefault(uid)); }

        public ValueTask DisposeAsync() { server.ClosedFolders++; return ValueTask.CompletedTask; }
    }

    private sealed class FakeServer : IImapConnector
    {
        public Dictionary<string, (uint Validity, Dictionary<uint, MimeMessage?> Messages)> Folders { get; } = new() { ["INBOX"] = (7, []) };
        public List<(string Folder, DateTimeOffset Since)> SinceCalls { get; } = [];
        public List<(string Folder, uint Last)> AfterCalls { get; } = [];
        public List<uint> Fetched { get; } = [];
        public uint[]? Window { get; set; }
        public Dictionary<uint, ImapMessageInfo> Info { get; } = [];
        public List<string> ReadOnlyOpens { get; } = [];
        public int ClosedFolders { get; set; }
        public int Connects { get; private set; }
        public int SessionsDisposed { get; private set; }
        public (string User, string Password)? LastLogin { get; private set; }
        public Exception? ConnectFails { get; set; }

        public Task<IImapSession> ConnectAsync(string user, string password, CancellationToken ct)
        {
            Connects++; LastLogin = (user, password);
            return ConnectFails is null ? Task.FromResult<IImapSession>(new Session(this)) : Task.FromException<IImapSession>(ConnectFails);
        }

        private sealed class Session(FakeServer s) : IImapSession
        {
            public Task<IImapFolder> OpenReadOnlyAsync(string folder, CancellationToken ct)
            {
                s.ReadOnlyOpens.Add(folder);
                var (v, m) = s.Folders[folder];
                return Task.FromResult<IImapFolder>(new FakeFolder(v, m, s, folder));
            }
            public ValueTask DisposeAsync() { s.SessionsDisposed++; return ValueTask.CompletedTask; }
        }
    }

    private sealed class Secrets(string? password) : ISecretProvider
    {
        public string? Get(string name) => name == "imap-gmail-2.txt" ? password : null;
    }

    private static MimeMessage Mail(string? messageId, string subject = "Your bill", string body = "Pay by 15/01/2027.", params string[] auth)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("Energy Co", "billing@energy.example"));
        m.To.Add(new MailboxAddress("Alex", "me@example.com"));
        m.Subject = subject;
        m.Date = new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.FromHours(11));
        if (messageId is not null) m.MessageId = messageId;
        else m.Headers.Remove(HeaderId.MessageId);   // MimeKit invents one for a message built in code
        m.Body = new TextPart("plain") { Text = body };
        for (var i = auth.Length - 1; i >= 0; i--) m.Headers.Insert(0, "Authentication-Results", auth[i]);
        return m;
    }

    private ImapSource Source(FakeServer server, string? password = "app-password-123", params string[] folders) =>
        new("gmail-2", "me@example.com", folders, 14, server, new Secrets(password), _store, _clock, NullLogger<ImapSource>.Instance);

    private static async Task<List<MailItem>> Drain(ImapSource s)
    {
        var items = new List<MailItem>();
        await foreach (var m in s.GetNewMessagesAsync(default)) items.Add(m);
        return items;
    }

    private static async Task<Dictionary<string, string>> Saved(IStateStore store) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>((await store.GetCheckpointAsync("gmail-2", default))!.Value)!;

    // ---------------- first run and checkpoints ----------------

    [Fact]
    public async Task The_first_run_scans_the_backfill_window_oldest_uid_first_and_maps_messages()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [12] = Mail("<b@x>", "Second"), [10] = Mail("<a@x>", "First") });
        var items = await Drain(Source(server));

        items.Select(i => i.Subject).ShouldBe(["First", "Second"]);
        var m = items[0];
        (m.AccountId, m.SourceKind, m.MessageId, m.FromAddress).ShouldBe(("gmail-2", "imap", "a@x", "billing@energy.example"));
        server.SinceCalls.Single().Since.ShouldBe(new DateTimeOffset(2026, 11, 26, 1, 0, 0, TimeSpan.Zero));   // 14 days back
        server.AfterCalls.ShouldBeEmpty();
        server.LastLogin.ShouldBe(("me@example.com", "app-password-123"));
    }

    [Fact]
    public async Task The_checkpoint_is_uidvalidity_and_the_highest_uid_and_is_stored_only_on_commit()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [10] = Mail("<a@x>"), [12] = Mail("<b@x>") });
        var s = Source(server);
        await Drain(s);
        (await _store.GetCheckpointAsync("gmail-2", default)).ShouldBeNull();

        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-2", default))!.Kind.ShouldBe("imap_uid");
        (await Saved(_store))["INBOX"].ShouldBe("7:12");
    }

    [Fact]
    public async Task The_next_run_asks_only_for_uids_after_the_stored_one()
    {
        await _store.SetCheckpointAsync("gmail-2", new Checkpoint("imap_uid", "{\"INBOX\":\"7:10\"}"), default);
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [10] = Mail("<a@x>"), [11] = Mail("<c@x>", "New") });

        var items = await Drain(Source(server));
        items.Select(i => i.Subject).ShouldBe(["New"]);
        server.AfterCalls.Single().ShouldBe(("INBOX", 10u));
        server.SinceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_changed_uidvalidity_rescans_the_window_and_skips_what_was_already_handled_by_message_id()
    {
        await _store.SetCheckpointAsync("gmail-2", new Checkpoint("imap_uid", "{\"INBOX\":\"7:50\"}"), default);
        await _store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("gmail-2", "done@x", MessageOutcome.Shadow, 0, null), DateTimeOffset.UtcNow, []), default);
        var server = new FakeServer();
        server.Folders["INBOX"] = (99, new() { [1] = Mail("<done@x>"), [2] = Mail("<fresh@x>") });   // renumbered from 1

        var s = Source(server);
        var items = await Drain(s);

        items.Select(i => i.MessageId).ShouldBe(["fresh@x"]);
        server.SinceCalls.Count.ShouldBe(1);
        server.AfterCalls.ShouldBeEmpty();
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("99:2");
    }

    [Fact]
    public async Task Each_folder_has_its_own_state_and_other_folders_keep_theirs()
    {
        await _store.SetCheckpointAsync("gmail-2", new Checkpoint("imap_uid", "{\"Other\":\"3:5\"}"), default);
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [4] = Mail("<a@x>") });
        server.Folders["Bills"] = (8, new() { [9] = Mail("<b@x>") });
        var s = Source(server, folders: ["INBOX", "Bills"]);
        await Drain(s);
        await s.CommitCheckpointAsync(default);

        var saved = await Saved(_store);
        (saved["INBOX"], saved["Bills"], saved["Other"]).ShouldBe(("7:4", "8:9", "3:5"));
    }

    [Fact]
    public async Task An_empty_folder_still_gets_a_checkpoint_so_the_next_run_is_incremental()
    {
        var s = Source(new FakeServer());
        await Drain(s);
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("7:0");
    }

    [Fact]
    public async Task A_quiet_window_does_not_store_uid_zero_which_would_re_fetch_the_whole_folder_next_time()
    {
        var server = new FakeServer { Window = [] };   // nothing arrived in the last 14 days, but the folder has older mail
        server.Folders["INBOX"] = (7, new() { [1] = Mail("<a@x>"), [2] = Mail("<b@x>"), [3] = Mail("<c@x>") });
        var s = Source(server);
        (await Drain(s)).ShouldBeEmpty();
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("7:3");   // from here on only newer mail is new

        var next = new FakeServer { Window = [] };
        next.Folders["INBOX"] = (7, new() { [1] = Mail("<a@x>"), [2] = Mail("<b@x>"), [3] = Mail("<c@x>"), [4] = Mail("<d@x>") });
        (await Drain(Source(next))).Select(i => i.MessageId).ShouldBe(["d@x"]);
        next.Fetched.ShouldBe([4u]);   // the old messages were never downloaded
    }

    [Fact]
    public async Task After_a_uidvalidity_change_with_an_empty_window_the_folders_current_top_is_stored()
    {
        await _store.SetCheckpointAsync("gmail-2", new Checkpoint("imap_uid", "{\"INBOX\":\"7:50\"}"), default);
        var server = new FakeServer { Window = [] };
        server.Folders["INBOX"] = (99, new() { [1] = Mail("<a@x>"), [2] = Mail("<b@x>") });
        var s = Source(server);
        await Drain(s);
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("99:2");
    }

    [Fact]
    public async Task The_servers_receipt_time_is_used_not_the_sender_controlled_date_header()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [1] = Mail("<a@x>") });   // its Date header says 9 December
        server.Info[1] = new ImapMessageInfo(1000, new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero));
        (await Drain(Source(server))).Single().ReceivedAt.ShouldBe(new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_huge_message_is_skipped_by_its_size_without_being_downloaded()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [1] = Mail("<big@x>"), [2] = Mail("<ok@x>") });
        server.Info[1] = new ImapMessageInfo(ImapSource.MaxMessageBytes + 1, null);
        var s = Source(server);
        (await Drain(s)).Select(i => i.MessageId).ShouldBe(["ok@x"]);
        server.Fetched.ShouldBe([2u]);
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("7:2");   // and it is not tried again next cycle
    }

    [Fact]
    public async Task Messages_already_handled_are_not_returned_but_still_advance_the_uid()
    {
        await _store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("gmail-2", "old@x", MessageOutcome.NoItems, 0, null), DateTimeOffset.UtcNow, []), default);
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [5] = Mail("<old@x>") });
        var s = Source(server);
        (await Drain(s)).ShouldBeEmpty();
        await s.CommitCheckpointAsync(default);
        (await Saved(_store))["INBOX"].ShouldBe("7:5");
    }

    [Fact]
    public async Task A_message_deleted_since_it_was_listed_is_skipped()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [1] = null, [2] = Mail("<b@x>") });
        (await Drain(Source(server))).Select(i => i.MessageId).ShouldBe(["b@x"]);
    }

    [Fact]
    public async Task Stopping_early_stores_nothing()
    {
        var server = new FakeServer();
        server.Folders["INBOX"] = (7, new() { [1] = Mail("<a@x>"), [2] = Mail("<b@x>") });
        var s = Source(server);
        await foreach (var _ in s.GetNewMessagesAsync(default)) break;
        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-2", default)).ShouldBeNull();
    }

    // ---------------- ids ----------------

    [Fact]
    public void A_missing_message_id_gets_a_stable_stand_in_from_the_folder_and_uid() =>
        ImapSource.MessageIdOf(Mail(null), "INBOX", 7, 42).ShouldBe("imap:INBOX:7:42");

    [Fact]
    public void A_very_long_message_id_is_replaced_by_its_hash()
    {
        var id = ImapSource.MessageIdOf(Mail("<" + new string('a', 500) + "@x>"), "INBOX", 7, 1);
        id.ShouldStartWith("mid-");
        id.Length.ShouldBe(4 + 64);
        id.ShouldBe(ImapSource.MessageIdOf(Mail("<" + new string('a', 500) + "@x>"), "INBOX", 9, 99));   // the same message keeps the same id
    }

    [Theory]
    [InlineData("7:12", 7u, 12u)]
    [InlineData("0:0", 0u, 0u)]
    public void Checkpoint_values_are_read_back(string value, uint validity, uint last) => ImapSource.ParseState(value).ShouldBe((validity, last));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("a:b")]
    [InlineData("1:2:3")]
    [InlineData("-1:5")]
    public void A_damaged_checkpoint_value_is_ignored_and_treated_as_a_first_run(string? value) => ImapSource.ParseState(value).ShouldBeNull();

    // ---------------- credentials ----------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_missing_app_password_means_sign_in_again_and_no_connection_is_made(string? password)
    {
        var server = new FakeServer();
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => Drain(Source(server, password)));
        ex.Message.ShouldContain("imap-gmail-2.txt");
        server.Connects.ShouldBe(0);
    }

    [Fact]
    public async Task A_refused_app_password_means_sign_in_again()
    {
        var server = new FakeServer { ConnectFails = new AuthenticationException("bad credentials") };
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => Drain(Source(server)));
        ex.AccountId.ShouldBe("gmail-2");
        ex.Message.ShouldNotContain("app-password-123");
    }

    [Fact]
    public async Task Other_connection_failures_are_not_mistaken_for_a_bad_password()
    {
        var server = new FakeServer { ConnectFails = new IOException("network down") };
        await Should.ThrowAsync<IOException>(() => Drain(Source(server)));
    }

    // ---------------- read-only, always ----------------

    [Fact]
    public async Task Every_folder_is_opened_read_only_and_the_session_is_closed()
    {
        var server = new FakeServer();
        server.Folders["Bills"] = (8, []);
        await Drain(Source(server, folders: ["INBOX", "Bills"]));
        server.ReadOnlyOpens.ShouldBe(["INBOX", "Bills"]);   // the only way to open a folder in this design is read-only
        (server.ClosedFolders, server.SessionsDisposed).ShouldBe((2, 1));
    }

    [Fact]
    public void No_code_path_anywhere_opens_a_folder_for_writing()
    {
        var root = FindRepoRoot();
        if (root is null) return;   // running outside a checkout: the structural guarantee above still holds
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("ReadWrite", StringComparison.Ordinal)
                        && File.ReadAllText(f).Contains("FolderAccess", StringComparison.Ordinal))
            .ToList();
        offenders.ShouldBeEmpty();

        var imap = File.ReadAllText(Directory.EnumerateFiles(Path.Combine(root, "src"), "ImapSource.cs", SearchOption.AllDirectories).First());
        imap.ShouldContain("FolderAccess.ReadOnly");
        imap.ShouldContain("CloseAsync(false)");   // never expunge
        imap.ShouldNotContain("StoreAsync");       // MailKit's flag-changing call
        imap.ShouldNotContain("AppendAsync");
        imap.ShouldNotContain("DeleteAsync");
        imap.ShouldNotContain("MoveToAsync");
        imap.ShouldNotContain("ExpungeAsync");
    }

    private static string? FindRepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MailReminder.slnx"))) return d.FullName;
        return null;
    }

    // ---------------- sender verification over IMAP ----------------

    [Fact]
    public async Task The_verdict_comes_from_the_topmost_gmail_header_only()
    {
        var server = new FakeServer();
        const string real = "mx.google.com; dkim=pass; spf=pass";                          // no dmarc result of its own
        const string planted = "mx.google.com; dmarc=pass header.from=energy.example";     // added by the sender, lower down
        server.Folders["INBOX"] = (7, new() { [1] = Mail("<a@x>", auth: [real, planted]), [2] = Mail("<b@x>", auth: ["mx.google.com; dmarc=fail"]), [3] = Mail("<c@x>", auth: ["mx.google.com; dmarc=pass header.from=energy.example"]) });
        var items = await Drain(Source(server));
        items.Select(i => i.SenderAuthenticated).ShouldBe([null, false, true]);
    }
}
