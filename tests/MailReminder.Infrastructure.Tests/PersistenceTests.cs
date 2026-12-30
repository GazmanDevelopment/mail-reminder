using Microsoft.Data.Sqlite;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure.Tests;

public class SqliteStateStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private string Db => _dir.File("data/state.db");

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private async Task<SqliteStateStore> Store()
    {
        var s = new SqliteStateStore(Db, _clock);
        await s.MigrateAsync(default);
        return s;
    }

    private long Count(string table)
    {
        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }

    private static ExtractionRecord Extraction(int index = 0, string raw = "{\"kind\":\"bill\"}") =>
        new(index, "model", "v6", raw, "excerpt around the date", ValidationStatus.Accepted, ["MID_CONFIDENCE"]);

    private static MessageCommit Commit(string id = "m1", string key = "k1", ReminderStatus status = ReminderStatus.Shadow,
        MessageOutcome outcome = MessageOutcome.Shadow, int attempts = 0, DateTimeOffset? received = null, bool withItem = true) =>
        new(new ProcessedMessage("acct", id, outcome, attempts, null), received ?? new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero),
            withItem ? [new ItemCommit(Extraction(), new ReminderCommit(key, status, [InviteRole.Spouse, InviteRole.Work]))] : []);

    // ---------------- migrations ----------------

    [Fact]
    public async Task Migrate_creates_the_four_tables_and_sets_the_schema_version()
    {
        await Store();
        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }
        tables.ShouldBe(["checkpoints", "extractions", "processed_messages", "reminders"]);

        using var version = c.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        Convert.ToInt32(version.ExecuteScalar()).ShouldBe(SqliteStateStore.Migrations.Length);
    }

    [Fact]
    public async Task Migrate_is_safe_to_run_on_every_start_and_keeps_the_data()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit(), default);
        await s.MigrateAsync(default);
        await Store();
        Count("processed_messages").ShouldBe(1);
    }

    [Fact]
    public async Task A_database_from_a_newer_build_is_refused()
    {
        await Store();
        using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await new SqliteStateStore(Db, _clock).MigrateAsync(default));
        ex.Message.ShouldContain("newer");
    }

    [Fact]
    public async Task Uses_write_ahead_logging_for_crash_safety()
    {
        await Store();
        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        cmd.ExecuteScalar()!.ToString().ShouldBe("wal");
    }

    [Fact]
    public void Constructing_the_store_has_no_side_effects_on_disk()
    {
        _ = new SqliteStateStore(Db, _clock);   // `auth` builds the same container and must not create folders
        Directory.Exists(_dir.File("data")).ShouldBeFalse();
    }

    [Fact]
    public async Task Creates_the_data_directory_when_it_is_missing()
    {
        Directory.Exists(_dir.File("data")).ShouldBeFalse();
        await Store();
        Directory.Exists(_dir.File("data")).ShouldBeTrue();
    }

    // ---------------- checkpoints ----------------

    [Fact]
    public async Task Checkpoints_round_trip_and_are_replaced_by_the_next_save()
    {
        var s = await Store();
        (await s.GetCheckpointAsync("acct", default)).ShouldBeNull();
        await s.SetCheckpointAsync("acct", new Checkpoint("graph_delta", "{\"Inbox\":\"link-1\"}"), default);
        await s.SetCheckpointAsync("acct", new Checkpoint("graph_delta", "{\"Inbox\":\"link-2\"}"), default);
        (await s.GetCheckpointAsync("acct", default))!.Value.ShouldBe("{\"Inbox\":\"link-2\"}");
        (await s.GetCheckpointAsync("other", default)).ShouldBeNull();
        Count("checkpoints").ShouldBe(1);
    }

    // ---------------- messages ----------------

    [Fact]
    public async Task A_committed_message_round_trips_with_its_extraction_and_reminder()
    {
        var s = await Store();
        var result = await s.CommitMessageAsync(Commit(), default);
        result.ShouldBe(new CommitResult(1, 0));

        var m = await s.GetMessageAsync("acct", "m1", default);
        (m!.Outcome, m.Attempts, m.LastError, m.IsFinal).ShouldBe((MessageOutcome.Shadow, 0, null, true));
        (await s.GetMessageAsync("acct", "nope", default)).ShouldBeNull();
        (await s.GetMessageAsync("other", "m1", default)).ShouldBeNull();

        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT e.model, e.prompt_version, e.raw_json, e.source_excerpt, e.validation, e.reasons, r.dedupe_key, r.status, r.attendees, r.graph_event_id FROM extractions e JOIN reminders r ON r.extraction_id = e.id";
        using var rd = cmd.ExecuteReader();
        rd.Read().ShouldBeTrue();
        (rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3), rd.GetString(4)).ShouldBe(("model", "v6", "{\"kind\":\"bill\"}", "excerpt around the date", "Accepted"));
        rd.GetString(5).ShouldBe("[\"MID_CONFIDENCE\"]");
        (rd.GetString(6), rd.GetString(7), rd.GetString(8)).ShouldBe(("k1", "Shadow", "[\"spouse\",\"work\"]"));
        rd.IsDBNull(9).ShouldBeTrue();   // no calendar event in shadow mode
    }

    [Fact]
    public async Task The_same_dedupe_key_is_stored_once_and_the_repeat_is_counted_as_a_duplicate()
    {
        var s = await Store();
        (await s.CommitMessageAsync(Commit("m1", "same"), default)).ShouldBe(new CommitResult(1, 0));
        (await s.CommitMessageAsync(Commit("m2", "same"), default)).ShouldBe(new CommitResult(0, 1));
        Count("reminders").ShouldBe(1);
        Count("processed_messages").ShouldBe(2);
    }

    [Fact]
    public async Task A_message_with_no_items_stores_only_the_log_row()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit(outcome: MessageOutcome.NoItems, withItem: false), default);
        (Count("processed_messages"), Count("extractions"), Count("reminders")).ShouldBe((1, 0, 0));
    }

    [Fact]
    public async Task A_review_item_without_a_reminder_still_stores_its_extraction()
    {
        var s = await Store();
        var commit = new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Rejected, 0, null), DateTimeOffset.UtcNow,
            [new ItemCommit(Extraction(), null)]);
        await s.CommitMessageAsync(commit, default);
        (Count("extractions"), Count("reminders")).ShouldBe((1, 0));
    }

    [Fact]
    public async Task An_error_message_is_updated_in_place_by_the_next_attempt()
    {
        var s = await Store();
        await s.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Error, 1, "ExtractionParseException"), DateTimeOffset.UtcNow, []), default);
        (await s.GetMessageAsync("acct", "m1", default))!.IsFinal.ShouldBeFalse();
        await s.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Error, 3, "ExtractionParseException"), DateTimeOffset.UtcNow, []), default);
        var m = (await s.GetMessageAsync("acct", "m1", default))!;
        (m.Attempts, m.LastError, m.IsFinal).ShouldBe((3, "ExtractionParseException", true));
        Count("processed_messages").ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_commit_leaves_nothing_behind()
    {
        var s = await Store();
        var bad = new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Shadow, 0, null), DateTimeOffset.UtcNow,
        [
            new ItemCommit(Extraction(0), new ReminderCommit("k1", ReminderStatus.Shadow, [])),
            new ItemCommit(Extraction(1, raw: null!), null),     // NOT NULL violation after the first item was inserted
        ]);
        await Should.ThrowAsync<Exception>(() => s.CommitMessageAsync(bad, default));
        (Count("processed_messages"), Count("extractions"), Count("reminders")).ShouldBe((0L, 0L, 0L));

        // The message is still unprocessed, so the next attempt succeeds cleanly with no duplicates.
        await s.CommitMessageAsync(Commit("m1", "k1"), default);
        (Count("processed_messages"), Count("extractions"), Count("reminders")).ShouldBe((1L, 1L, 1L));
    }

    [Fact]
    public async Task The_invited_roles_are_stored_apart_from_the_resolved_roles()
    {
        var s = await Store();
        var withInvite = new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Written, 0, null), DateTimeOffset.UtcNow,
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{}", "x", ValidationStatus.Accepted, []),
                new ReminderCommit("k1", ReminderStatus.Created, [InviteRole.Spouse, InviteRole.Work], "AAMk-1", [InviteRole.Work]))]);
        await s.CommitMessageAsync(withInvite, default);
        await s.CommitMessageAsync(Commit("m2", "k2"), default);   // a shadow row: nothing invited

        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        string?[] Row(string key)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT attendees, invited FROM reminders WHERE dedupe_key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            using var r = cmd.ExecuteReader();
            r.Read();
            return [r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)];
        }
        Row("k1").ShouldBe(["[\"spouse\",\"work\"]", "[\"work\"]"]);
        Row("k2")[1].ShouldBeNull();
    }

    [Fact]
    public async Task A_shadow_row_upgraded_to_a_real_event_also_records_who_was_invited()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("m1", "k1"), default);
        await s.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", "m1", MessageOutcome.Written, 0, null), DateTimeOffset.UtcNow,
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{}", "x", ValidationStatus.Accepted, []),
                new ReminderCommit("k1", ReminderStatus.Created, [InviteRole.Work], "AAMk-1", [InviteRole.Work]))]), default);

        using var c = new SqliteConnection($"Data Source={Db}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT invited FROM reminders WHERE dedupe_key = 'k1'";
        cmd.ExecuteScalar().ShouldBe("[\"work\"]");
    }

    [Fact]
    public async Task A_version_1_database_is_upgraded_in_place_and_keeps_its_data()
    {
        // Build a database exactly as the first release did, with a row in it, then let the current code open it.
        using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            Directory.CreateDirectory(_dir.File("data"));
            c.Open();
            foreach (var sql in new[] { SqliteStateStore.Migrations[0], "PRAGMA user_version = 1;",
                "INSERT INTO extractions (id, account_id, message_id, item_index, model, prompt_version, raw_json, validation, created_at) VALUES (1,'a','m',0,'x','v','{}','Accepted','2026-12-01');",
                "INSERT INTO reminders (dedupe_key, extraction_id, status, attendees, created_at, updated_at) VALUES ('old',1,'Created','[]','2026-12-01','2026-12-01');" })
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();

        var s = await Store();   // migrates
        (await s.GetReminderAsync("old", default))!.Status.ShouldBe(ReminderStatus.Created);   // the old row survived
        using var check = new SqliteConnection($"Data Source={Db}");
        check.Open();
        using var v = check.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        Convert.ToInt32(v.ExecuteScalar()).ShouldBe(SqliteStateStore.Migrations.Length);
        SqliteStateStore.Migrations.Length.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Extraction_ids_are_never_reused_so_old_reminders_cannot_point_at_a_new_message()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("old", "key-old"), default);
        long Max()
        {
            using var c = new SqliteConnection($"Data Source={Db}");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(id), 0) FROM extractions";
            return (long)cmd.ExecuteScalar()!;
        }
        var first = Max();

        _clock.Now = _clock.Now.AddDays(200);
        await s.PurgeAsync(_clock.Now, 90, 365, 30, default);   // removes every extraction
        Count("extractions").ShouldBe(0);
        await s.CommitMessageAsync(Commit("new", "key-new"), default);
        Max().ShouldBeGreaterThan(first);
    }

    [Fact]
    public async Task Data_survives_a_restart()
    {
        var first = await Store();
        await first.CommitMessageAsync(Commit(), default);
        await first.SetCheckpointAsync("acct", new Checkpoint("graph_delta", "{}"), default);
        SqliteConnection.ClearAllPools();

        var second = await Store();   // a new process opening the same file
        (await second.GetMessageAsync("acct", "m1", default))!.Outcome.ShouldBe(MessageOutcome.Shadow);
        (await second.GetCheckpointAsync("acct", default))!.Kind.ShouldBe("graph_delta");
        (await second.CommitMessageAsync(Commit("m1", "k1"), default)).DuplicateReminders.ShouldBe(1);   // replay adds nothing
        Count("reminders").ShouldBe(1);
    }

    [Fact]
    public async Task Parameters_are_bound_so_odd_ids_cannot_inject_sql()
    {
        var s = await Store();
        const string evil = "x'); DROP TABLE reminders; --";
        await s.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", evil, MessageOutcome.NoItems, 0, null), DateTimeOffset.UtcNow, []), default);
        (await s.GetMessageAsync("acct", evil, default))!.Outcome.ShouldBe(MessageOutcome.NoItems);
        Count("reminders").ShouldBe(0);   // the table still exists
    }

    // ---------------- retention ----------------

    [Fact]
    public async Task Retention_removes_old_extractions_and_message_log_rows_but_keeps_reminders()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("old", "key-old"), default);     // stored "now" = 10 Dec 2026
        _clock.Now = _clock.Now.AddDays(100);
        await s.CommitMessageAsync(Commit("recent", "key-new"), default);

        var removed = await s.PurgeAsync(_clock.Now, extractionDays: 90, messageLogDays: 365, messageDetailDays: 30, default);
        removed.ShouldBe(1);                                                // the 100-day-old extraction only
        (Count("extractions"), Count("processed_messages"), Count("reminders")).ShouldBe((1L, 2L, 2L));

        _clock.Now = _clock.Now.AddDays(300);
        await s.PurgeAsync(_clock.Now, 90, 365, 30, default);
        (Count("extractions"), Count("processed_messages"), Count("reminders")).ShouldBe((0L, 1L, 2L));
    }
}
