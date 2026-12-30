using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MailReminder.Infrastructure.Persistence;

/// <summary>
/// The message log for the web page. It opens the database read-only (and sets query_only as well), so nothing on this path can
/// write, whatever the SQL says. The sender and subject (cleaned and shortened when stored, and blanked by retention), the sender's domain and a short summary of each item leave the database, never a body.
/// </summary>
public sealed class SqliteMessageLogReader : IMessageLogReader
{
    private const int MaxText = 60;
    private readonly string _connectionString;

    public SqliteMessageLogReader(IOptions<StorageOptions> storage) : this(storage.Value.DatabasePath) { }

    public SqliteMessageLogReader(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
    }

    public async Task<MessageLogPage> ReadAsync(MessageLogQuery query, CancellationToken ct)
    {
        try { return await ReadCoreAsync(query, ct); }
        // Only "cannot open" (the file is not there yet) and "no such table or column" (not migrated yet) mean "not ready". Anything else is a real fault.
        catch (SqliteException ex) when (ex.SqliteErrorCode is 14 or 1) { throw new MessageLogUnavailableException(ex); }
    }

    private async Task<MessageLogPage> ReadCoreAsync(MessageLogQuery query, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 5000;";
            await pragma.ExecuteNonQueryAsync(ct);
        }

        var (where, bind) = Where(query);

        int total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM processed_messages WHERE " + where;
            bind(count);
            total = Convert.ToInt32(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var rows = new List<(string Account, string Message, DateTimeOffset Received, DateTimeOffset Processed, MessageOutcome Outcome, int Attempts, string? Domain, int? Waiting, string? Sender, string? Subject)>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText =
                """
                SELECT account_id, message_id, received_at, processed_at, outcome, attempts, sender_domain, items_waiting, sender, subject
                FROM processed_messages WHERE
                """ + " " + where + " ORDER BY received_at DESC, rowid DESC LIMIT $take OFFSET $skip";
            bind(list);
            list.Parameters.AddWithValue("$take", Math.Clamp(query.Take, 1, 500));
            list.Parameters.AddWithValue("$skip", Math.Max(0, query.Skip));
            await using var r = await list.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!Enum.TryParse<MessageOutcome>(r.GetString(4), out var outcome)) outcome = MessageOutcome.Error;
                rows.Add((r.GetString(0), r.GetString(1), ParseTime(r.GetString(2)), ParseTime(r.GetString(3)), outcome, r.GetInt32(5),
                    r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt32(7),
                    r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)));
            }
        }

        var result = new List<MessageLogRow>(rows.Count);
        foreach (var row in rows)
            result.Add(new MessageLogRow(row.Account, row.Message, row.Received, row.Processed, row.Outcome, row.Attempts, row.Domain,
                await ReadItemsAsync(conn, row.Account, row.Message, ct), row.Waiting, row.Sender, row.Subject));

        var accounts = new List<string>();
        await using (var distinct = conn.CreateCommand())
        {
            distinct.CommandText = "SELECT DISTINCT account_id FROM processed_messages ORDER BY account_id LIMIT 50";
            await using var r = await distinct.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) accounts.Add(r.GetString(0));
        }
        return new MessageLogPage(result, total, accounts);
    }

    /// <summary>
    /// The WHERE clause, built only from fixed text. Every value the person typed travels as a parameter, and the % and _ they might type
    /// are escaped so they match themselves instead of acting as wildcards. SQLite's LIKE ignores capitals for ASCII letters only.
    /// </summary>
    internal static (string Sql, Action<SqliteCommand> Bind) Where(MessageLogQuery query)
    {
        var parts = new List<string> { "received_at >= $f", "received_at < $t" };
        var f = query.Filter;
        var outcomes = f?.Status is { } g ? MessageStatus.Outcomes(g) : [];
        if (f?.Account is not null) parts.Add("account_id = $account");
        if (f?.Status is { } status)
        {
            var inGroup = "outcome IN (" + string.Join(", ", outcomes.Select((_, i) => "$o" + i.ToString(CultureInfo.InvariantCulture))) + ")";
            // The list shows an outcome it does not recognise as Failed (see Read), so the Failed filter has to find those too.
            parts.Add(status == StatusGroup.Failed
                ? "(" + inGroup + " OR outcome NOT IN (" + string.Join(", ", Enum.GetNames<MessageOutcome>().Select((_, i) => "$k" + i.ToString(CultureInfo.InvariantCulture))) + "))"
                : inGroup);
        }
        if (f?.Sender is not null) parts.Add("(sender LIKE $sender ESCAPE '\\' OR sender_domain LIKE $sender ESCAPE '\\')");
        if (f?.Subject is not null) parts.Add("subject LIKE $subject ESCAPE '\\'");
        if (f?.Invite is { } invite)
        {
            // Exactly the rows whose column reads "Invited" or "Would invite": a real event's invited list, or in shadow mode the chosen list
            // limited to the invitees that are switched on. An event with no record of who was invited (invited is null) and a role the
            // settings switch off are not matches. Like the list, only each item's latest extraction counts (a message saved twice keeps the
            // newest rows). The patterns and the 1/0 are fixed text, and the lists only ever hold the names the app wrote, such as ["work","spouse"].
            var on = query.Switches ?? InviteSwitches.AllOn;
            var tests = new List<string>();
            if (invite is InviteFilter.Work or InviteFilter.Anyone)
                tests.Add($"(CASE r.status WHEN 'Shadow' THEN ({(on.Work ? "1" : "0")} AND r.attendees LIKE $work) ELSE r.invited LIKE $work END)");
            if (invite is InviteFilter.Spouse or InviteFilter.Anyone)
                tests.Add($"(CASE r.status WHEN 'Shadow' THEN ({(on.Spouse ? "1" : "0")} AND r.attendees LIKE $spouse) ELSE r.invited LIKE $spouse END)");
            parts.Add("EXISTS (SELECT 1 FROM extractions e JOIN reminders r ON r.extraction_id = e.id " +
                      "WHERE e.account_id = processed_messages.account_id AND e.message_id = processed_messages.message_id " +
                      "AND e.id = (SELECT MAX(e2.id) FROM extractions e2 WHERE e2.account_id = e.account_id AND e2.message_id = e.message_id AND e2.item_index = e.item_index) " +
                      "AND (" + string.Join(" OR ", tests) + "))");
        }

        return (string.Join(" AND ", parts), cmd =>
        {
            cmd.Parameters.AddWithValue("$f", Iso(query.From));
            cmd.Parameters.AddWithValue("$t", Iso(query.ToExclusive));
            if (f?.Account is not null) cmd.Parameters.AddWithValue("$account", f.Account);
            for (var i = 0; i < outcomes.Count; i++) cmd.Parameters.AddWithValue("$o" + i.ToString(CultureInfo.InvariantCulture), outcomes[i].ToString());
            if (f?.Status == StatusGroup.Failed)
                foreach (var (name, i) in Enum.GetNames<MessageOutcome>().Select((n, i) => (n, i))) cmd.Parameters.AddWithValue("$k" + i.ToString(CultureInfo.InvariantCulture), name);
            if (f?.Sender is not null) cmd.Parameters.AddWithValue("$sender", Contains(f.Sender));
            if (f?.Subject is not null) cmd.Parameters.AddWithValue("$subject", Contains(f.Subject));
            if (f?.Invite is InviteFilter.Work or InviteFilter.Anyone) cmd.Parameters.AddWithValue("$work", "%\"work\"%");
            if (f?.Invite is InviteFilter.Spouse or InviteFilter.Anyone) cmd.Parameters.AddWithValue("$spouse", "%\"spouse\"%");
        });
    }

    private static string Contains(string text) => "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    private static async Task<IReadOnlyList<MessageLogItem>> ReadItemsAsync(SqliteConnection conn, string account, string message, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        // The reminder made from an item (if it made one) says who was, or would be, invited. Only role names are read from it.
        cmd.CommandText =
            """
            SELECT e.item_index, e.raw_json, e.validation, e.duplicate_of, r.status, r.attendees, r.invited, r.suggest_why
            FROM extractions e LEFT JOIN reminders r ON r.extraction_id = e.id
            WHERE e.account_id = $a AND e.message_id = $m ORDER BY e.id
            """;
        cmd.Parameters.AddWithValue("$a", account);
        cmd.Parameters.AddWithValue("$m", message);
        var byIndex = new SortedDictionary<int, MessageLogItem>();   // a message that was saved twice keeps its latest rows
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (!Enum.TryParse<ValidationStatus>(r.GetString(2), out var validation)) validation = ValidationStatus.Review;
            ItemInvites? invites = null;
            if (!r.IsDBNull(4) && Enum.TryParse<ReminderStatus>(r.GetString(4), out var status))
                invites = new ItemInvites(Roles(r.IsDBNull(5) ? null : r.GetString(5)) ?? [], Roles(r.IsDBNull(6) ? null : r.GetString(6)), status,
                    SuggestReasons.FromStored(r.IsDBNull(7) ? null : r.GetInt64(7)));
            byIndex[r.GetInt32(0)] = Summarise(r.GetString(1), validation) with { IsRepeat = !r.IsDBNull(3), Invites = invites };
        }
        return [.. byIndex.Values];
    }

    /// <summary>A stored role list such as ["work","spouse"]. Null when nothing was stored; names it does not know are skipped.</summary>
    internal static List<InviteRole>? Roles(string? json)
    {
        if (json is null) return null;
        try
        {
            var roles = new List<InviteRole>();
            foreach (var name in JsonSerializer.Deserialize<string[]>(json) ?? [])
            {
                var role = name?.ToLowerInvariant() switch { "work" => InviteRole.Work, "spouse" => InviteRole.Spouse, _ => (InviteRole?)null };
                if (role is { } r && !roles.Contains(r)) roles.Add(r);
            }
            return roles;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The model's output is untrusted. Only a few short fields are read, control characters are dropped and each is cut short.</summary>
    internal static MessageLogItem Summarise(string rawJson, ValidationStatus validation)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new MessageLogItem("item", "", null, null, validation);
            var kind = Text(root, "kind") ?? "item";
            var who = Text(root, "counterparty") ?? Text(root, "title") ?? "";
            string? amount = root.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetDecimal(out var d)
                ? "$" + d.ToString("N2", CultureInfo.InvariantCulture) : null;
            var date = Text(root, "due_date") ?? Text(root, "start");
            if (date is not null && DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                date = parsed.ToString(date.Contains('T') ? "dd/MM/yyyy HH:mm" : "dd/MM/yyyy", CultureInfo.InvariantCulture);
            return new MessageLogItem(kind, who, amount, date, validation);
        }
        catch (JsonException)
        {
            return new MessageLogItem("item", "", null, null, validation);
        }
    }

    private static string? Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String) return null;
        var s = new string((p.GetString() ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length == 0) return null;
        return s.Length > MaxText ? s[..MaxText] + "…" : s;
    }

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.MinValue;
}
