using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MailReminder.Infrastructure.Persistence;

/// <summary>
/// SQLite state: checkpoints, the message log, extractions and reminders. Full email bodies are never stored.
/// Foreign keys are not enforced: retention removes old extractions while reminders (and their dedupe keys) stay.
/// </summary>
public sealed class SqliteStateStore : IStateStore
{
    /// <summary>Forward-only schema steps. Index + 1 is the schema version stored in PRAGMA user_version.</summary>
    internal static readonly string[] Migrations =
    [
        """
        CREATE TABLE checkpoints (
          account_id   TEXT PRIMARY KEY,
          kind         TEXT NOT NULL,
          value        TEXT NOT NULL,
          updated_at   TEXT NOT NULL
        );
        CREATE TABLE processed_messages (
          account_id   TEXT NOT NULL,
          message_id   TEXT NOT NULL,
          received_at  TEXT NOT NULL,
          outcome      TEXT NOT NULL,
          attempts     INTEGER NOT NULL DEFAULT 0,
          last_error   TEXT,
          processed_at TEXT NOT NULL,
          PRIMARY KEY (account_id, message_id)
        );
        CREATE TABLE extractions (
          id              INTEGER PRIMARY KEY AUTOINCREMENT,   -- ids are never reused: reminders outlive their extractions
          account_id      TEXT NOT NULL,
          message_id      TEXT NOT NULL,
          item_index      INTEGER NOT NULL,
          model           TEXT NOT NULL,
          prompt_version  TEXT NOT NULL,
          raw_json        TEXT NOT NULL,
          source_excerpt  TEXT,
          validation      TEXT NOT NULL,
          reasons         TEXT,
          created_at      TEXT NOT NULL
        );
        CREATE TABLE reminders (
          dedupe_key      TEXT PRIMARY KEY,
          extraction_id   INTEGER NOT NULL REFERENCES extractions(id),
          graph_event_id  TEXT,
          status          TEXT NOT NULL,
          attendees       TEXT,
          created_at      TEXT NOT NULL,
          updated_at      TEXT NOT NULL
        );
        CREATE INDEX ix_extractions_message ON extractions (account_id, message_id);
        CREATE INDEX ix_extractions_created ON extractions (created_at);
        CREATE INDEX ix_processed_at ON processed_messages (processed_at);
        """,
        // 2: who was actually invited, as opposed to who the policy resolved (the attendees column).
        "ALTER TABLE reminders ADD COLUMN invited TEXT;",
        // 3: the sender's domain (only the domain) and how many of the message's items were held back or rejected, so the web page can show which
        // email a row is and whether it is safe to archive even after retention has purged the extraction rows. Rows from before this stay NULL.
        "ALTER TABLE processed_messages ADD COLUMN sender_domain TEXT; ALTER TABLE processed_messages ADD COLUMN items_waiting INTEGER; CREATE INDEX ix_processed_received ON processed_messages (received_at);",
        // 4: the sender ("Name <address>") and subject, cleaned and shortened, for the web page. Retention blanks both after
        // Retention.MessageDetailDays; the row itself stays as the "already processed" marker until MessageLogDays. Older rows stay NULL.
        "ALTER TABLE processed_messages ADD COLUMN sender TEXT; ALTER TABLE processed_messages ADD COLUMN subject TEXT;",
        // 5: what a later email is compared with to spot a repeat (kind, cleaned name, time, and for bills amount and reference), kept with each
        // reminder (which is never purged), and, on each extraction, the key of the earlier reminder it repeats. Older rows stay NULL.
        "ALTER TABLE reminders ADD COLUMN match_kind TEXT; ALTER TABLE reminders ADD COLUMN match_party TEXT; ALTER TABLE reminders ADD COLUMN match_at TEXT; ALTER TABLE reminders ADD COLUMN match_amount TEXT; ALTER TABLE reminders ADD COLUMN match_ref TEXT; ALTER TABLE extractions ADD COLUMN duplicate_of TEXT; CREATE INDEX ix_reminders_match ON reminders (match_kind, match_at);",
        // 6: the web page finds the reminder made from each extraction.
        "CREATE INDEX ix_reminders_extraction ON reminders (extraction_id);",
        // 7: why the spouse was only suggested and not invited (1 = sender not trusted, 2 = sender not verified), so the page can say. NULL: not the case, or an older row.
        "ALTER TABLE reminders ADD COLUMN suggest_why INTEGER;",
    ];

    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly TimeProvider _clock;

    public SqliteStateStore(IOptions<StorageOptions> storage, TimeProvider clock)
        : this(storage.Value.DatabasePath, clock) { }

    public SqliteStateStore(string databasePath, TimeProvider clock)
    {
        _clock = clock;
        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true,
            ForeignKeys = false,   // Microsoft.Data.Sqlite enables them by default; retention must be free to delete old extractions
        }.ToString();
    }

    /// <summary>Brings the schema up to date. Safe to call on every start.</summary>
    public async Task MigrateAsync(CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_databasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);   // only when the worker really starts, never as a side effect of `auth`
        await using var conn = await OpenAsync(ct);
        await Exec(conn, "PRAGMA journal_mode = WAL;", ct);   // crash-safe, and readers never block the writer

        var version = Convert.ToInt32(await Scalar(conn, "PRAGMA user_version;", ct), CultureInfo.InvariantCulture);
        if (version > Migrations.Length)
            throw new InvalidOperationException($"The database is at schema version {version}, newer than this build understands ({Migrations.Length}). Upgrade the app, don't downgrade it.");

        for (var v = version; v < Migrations.Length; v++)
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            await Exec(conn, Migrations[v], ct, tx);
            await Exec(conn, $"PRAGMA user_version = {v + 1};", ct, tx);
            await tx.CommitAsync(ct);
        }
    }

    public async Task<Checkpoint?> GetCheckpointAsync(string accountId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT kind, value FROM checkpoints WHERE account_id = $a", ("$a", accountId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Checkpoint(r.GetString(0), r.GetString(1)) : null;
    }

    public async Task SetCheckpointAsync(string accountId, Checkpoint checkpoint, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            """
            INSERT INTO checkpoints (account_id, kind, value, updated_at) VALUES ($a, $k, $v, $t)
            ON CONFLICT(account_id) DO UPDATE SET kind = excluded.kind, value = excluded.value, updated_at = excluded.updated_at
            """,
            ("$a", accountId), ("$k", checkpoint.Kind), ("$v", checkpoint.Value), ("$t", Now()));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ProcessedMessage?> GetMessageAsync(string accountId, string messageId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            "SELECT outcome, attempts, last_error FROM processed_messages WHERE account_id = $a AND message_id = $m",
            ("$a", accountId), ("$m", messageId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new ProcessedMessage(accountId, messageId, Enum.Parse<MessageOutcome>(r.GetString(0)), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2));
    }

    public async Task<CommitResult> CommitMessageAsync(MessageCommit commit, CancellationToken ct)
    {
        var now = Now();
        var m = commit.Message;
        int added = 0, duplicates = 0;

        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        foreach (var item in commit.Items)
        {
            var e = item.Extraction;
            await using var insert = Cmd(conn,
                """
                INSERT INTO extractions (account_id, message_id, item_index, model, prompt_version, raw_json, source_excerpt, validation, reasons, created_at, duplicate_of)
                VALUES ($a, $m, $i, $model, $pv, $raw, $x, $val, $r, $t, $dup);
                SELECT last_insert_rowid();
                """, tx,
                ("$a", m.AccountId), ("$m", m.MessageId), ("$i", e.ItemIndex), ("$model", e.Model), ("$pv", e.PromptVersion),
                ("$raw", e.RawJson), ("$x", e.SourceExcerpt), ("$val", e.Validation.ToString()),
                ("$r", JsonSerializer.Serialize(e.Reasons)), ("$t", now), ("$dup", e.DuplicateOf));
            var extractionId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

            if (item.Reminder is { } r)
            {
                var attendees = JsonSerializer.Serialize(r.Attendees.Select(a => a.ToString().ToLowerInvariant()));
                var invited = r.Invited is null ? null : JsonSerializer.Serialize(r.Invited.Select(a => a.ToString().ToLowerInvariant()));
                string? existingEventId = null; var exists = false;
                await using (var look = Cmd(conn, "SELECT graph_event_id FROM reminders WHERE dedupe_key = $k", tx, ("$k", r.DedupeKey)))
                await using (var rd = await look.ExecuteReaderAsync(ct))
                    if (await rd.ReadAsync(ct)) { exists = true; existingEventId = rd.IsDBNull(0) ? null : rd.GetString(0); }

                if (!exists)
                {
                    await using var ins = Cmd(conn,
                        """
                        INSERT INTO reminders (dedupe_key, extraction_id, graph_event_id, status, attendees, invited, created_at, updated_at, match_kind, match_party, match_at, match_amount, match_ref, suggest_why)
                        VALUES ($k, $e, $g, $s, $att, $inv, $t, $t, $mk, $mp, $ma, $mam, $mr, $sw)
                        """, tx,
                        ("$k", r.DedupeKey), ("$e", extractionId), ("$g", r.GraphEventId), ("$s", r.Status.ToString()), ("$att", attendees), ("$inv", invited), ("$t", now),
                        ("$mk", r.Match?.Kind.ToString()), ("$mp", r.Match?.Party), ("$ma", r.Match?.At), ("$mam", r.Match?.Amount), ("$mr", r.Match?.Reference),
                        ("$sw", r.SuggestWhy == SuggestReason.None ? null : (int)r.SuggestWhy));
                    await ins.ExecuteNonQueryAsync(ct);
                    added++;
                }
                else if (existingEventId is null && r.GraphEventId is not null)
                {
                    // A shadow row becomes a real reminder once its event exists. A written row is never downgraded.
                    await using var up = Cmd(conn,
                        """
                        UPDATE reminders SET graph_event_id = $g, status = $s, attendees = $att, invited = $inv, suggest_why = $sw, extraction_id = $e, updated_at = $t
                        WHERE dedupe_key = $k AND graph_event_id IS NULL
                        """, tx,
                        ("$k", r.DedupeKey), ("$e", extractionId), ("$g", r.GraphEventId), ("$s", r.Status.ToString()), ("$att", attendees), ("$inv", invited), ("$t", now),
                        ("$sw", r.SuggestWhy == SuggestReason.None ? null : (int)r.SuggestWhy));
                    await up.ExecuteNonQueryAsync(ct);
                    added++;
                }
                else duplicates++;
            }
        }

        await using var upsert = Cmd(conn,
            """
            INSERT INTO processed_messages (account_id, message_id, received_at, outcome, attempts, last_error, processed_at, sender_domain, items_waiting, sender, subject)
            VALUES ($a, $m, $rec, $o, $n, $err, $t, $dom, $wait, $snd, $subj)
            ON CONFLICT(account_id, message_id) DO UPDATE SET
              outcome = excluded.outcome, attempts = excluded.attempts, last_error = excluded.last_error, processed_at = excluded.processed_at,
              sender_domain = COALESCE(excluded.sender_domain, sender_domain), items_waiting = excluded.items_waiting,
              sender = COALESCE(excluded.sender, sender), subject = COALESCE(excluded.subject, subject)
            """, tx,
            ("$a", m.AccountId), ("$m", m.MessageId), ("$rec", commit.ReceivedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ("$o", m.Outcome.ToString()), ("$n", m.Attempts), ("$err", m.LastError), ("$t", now), ("$dom", commit.SenderDomain), ("$snd", commit.SenderDisplay), ("$subj", commit.Subject),
            ("$wait", commit.Items.Count(i => i.Extraction.Validation != ValidationStatus.Accepted)));
        await upsert.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
        return new CommitResult(added, duplicates);
    }

    public async Task<IReadOnlyList<ReminderMatchRecord>> GetReminderCandidatesAsync(ItemKind kind, string atFrom, string atTo, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn,
            """
            SELECT dedupe_key, status, graph_event_id, match_party, match_at, match_amount, match_ref
            FROM reminders
            WHERE match_kind = $k AND match_at >= $f AND match_at <= $t AND status IN ('Created', 'Shadow')
            ORDER BY match_at LIMIT 200
            """, ("$k", kind.ToString()), ("$f", atFrom), ("$t", atTo));
        var found = new List<ReminderMatchRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (r.IsDBNull(3) || r.IsDBNull(4) || !Enum.TryParse<ReminderStatus>(r.GetString(1), out var status)) continue;
            found.Add(new ReminderMatchRecord(r.GetString(0), status, r.IsDBNull(2) ? null : r.GetString(2),
                new ItemMatch(kind, r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6))));
        }
        return found;
    }

    public async Task<ReminderRecord?> GetReminderAsync(string dedupeKey, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = Cmd(conn, "SELECT status, graph_event_id FROM reminders WHERE dedupe_key = $k", ("$k", dedupeKey));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new ReminderRecord(dedupeKey, Enum.Parse<ReminderStatus>(r.GetString(0)), r.IsDBNull(1) ? null : r.GetString(1))
            : null;
    }

    public async Task<int> PurgeAsync(DateTimeOffset now, int extractionDays, int messageLogDays, int messageDetailDays, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        var total = 0;
        await using (var c = Cmd(conn, "DELETE FROM extractions WHERE created_at < $c", tx, ("$c", Iso(now.AddDays(-extractionDays)))))
            total += await c.ExecuteNonQueryAsync(ct);
        await using (var c = Cmd(conn, "DELETE FROM processed_messages WHERE processed_at < $c", tx, ("$c", Iso(now.AddDays(-messageLogDays)))))
            total += await c.ExecuteNonQueryAsync(ct);
        // Blank the text, keep the row. Done after the delete above, so rows about to go are not updated first.
        await using (var c = Cmd(conn, "UPDATE processed_messages SET sender = NULL, subject = NULL WHERE processed_at < $c AND (sender IS NOT NULL OR subject IS NOT NULL)", tx,
                         ("$c", Iso(now.AddDays(-messageDetailDays)))))
            total += await c.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return total;
    }

    public async Task<DigestStats> GetDigestStatsAsync(DateTimeOffset since, DateTimeOffset reviewSince, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var outcomes = new Dictionary<MessageOutcome, int>();
        await using (var c = Cmd(conn, "SELECT outcome, COUNT(*) FROM processed_messages WHERE processed_at >= $s GROUP BY outcome", ("$s", Iso(since))))
        await using (var r = await c.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                if (Enum.TryParse<MessageOutcome>(r.GetString(0), out var outcome)) outcomes[outcome] = r.GetInt32(1);

        await using var rc = Cmd(conn, "SELECT COUNT(*) FROM reminders WHERE status = $st AND created_at >= $r",
            ("$st", ReminderStatus.Review.ToString()), ("$r", Iso(reviewSince)));
        var review = Convert.ToInt32(await rc.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        await using var pc = Cmd(conn, "SELECT COUNT(*) FROM processed_messages WHERE outcome = $o AND attempts >= $a AND processed_at >= $s",
            ("$o", MessageOutcome.Error.ToString()), ("$a", ProcessedMessage.MaxAttempts), ("$s", Iso(since)));
        var parked = Convert.ToInt32(await pc.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return new DigestStats(outcomes, review, parked);
    }

    // ---------------- helpers ----------------

    private string Now() => Iso(_clock.GetUtcNow());
    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await Exec(conn, "PRAGMA busy_timeout = 5000;", ct);
        return conn;
    }

    private static SqliteCommand Cmd(SqliteConnection conn, string sql, params (string Name, object? Value)[] ps) => Cmd(conn, sql, null, ps);

    private static SqliteCommand Cmd(SqliteConnection conn, string sql, SqliteTransaction? tx, params (string Name, object? Value)[] ps)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static async Task Exec(SqliteConnection conn, string sql, CancellationToken ct, SqliteTransaction? tx = null)
    {
        await using var cmd = Cmd(conn, sql, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> Scalar(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = Cmd(conn, sql);
        return await cmd.ExecuteScalarAsync(ct);
    }
}
