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

        var from = Iso(query.From); var to = Iso(query.ToExclusive);

        int total;
        await using (var count = conn.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM processed_messages WHERE received_at >= $f AND received_at < $t";
            count.Parameters.AddWithValue("$f", from);
            count.Parameters.AddWithValue("$t", to);
            total = Convert.ToInt32(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var rows = new List<(string Account, string Message, DateTimeOffset Received, DateTimeOffset Processed, MessageOutcome Outcome, int Attempts, string? Domain, int? Waiting, string? Sender, string? Subject)>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText =
                """
                SELECT account_id, message_id, received_at, processed_at, outcome, attempts, sender_domain, items_waiting, sender, subject
                FROM processed_messages WHERE received_at >= $f AND received_at < $t
                ORDER BY received_at DESC, rowid DESC LIMIT $take OFFSET $skip
                """;
            list.Parameters.AddWithValue("$f", from);
            list.Parameters.AddWithValue("$t", to);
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
        return new MessageLogPage(result, total);
    }

    private static async Task<IReadOnlyList<MessageLogItem>> ReadItemsAsync(SqliteConnection conn, string account, string message, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT item_index, raw_json, validation, duplicate_of FROM extractions WHERE account_id = $a AND message_id = $m ORDER BY id";
        cmd.Parameters.AddWithValue("$a", account);
        cmd.Parameters.AddWithValue("$m", message);
        var byIndex = new SortedDictionary<int, MessageLogItem>();   // a message that was saved twice keeps its latest rows
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            if (!Enum.TryParse<ValidationStatus>(r.GetString(2), out var validation)) validation = ValidationStatus.Review;
            byIndex[r.GetInt32(0)] = Summarise(r.GetString(1), validation) with { IsRepeat = !r.IsDBNull(3) };
        }
        return [.. byIndex.Values];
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
