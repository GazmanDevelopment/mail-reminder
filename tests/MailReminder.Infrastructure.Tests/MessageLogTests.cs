using Microsoft.Data.Sqlite;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure.Tests;

public class SqliteMessageLogReaderTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private string Db => _dir.File("data/state.db");

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private async Task<(SqliteStateStore Store, SqliteMessageLogReader Reader)> Open()
    {
        var store = new SqliteStateStore(Db, _clock);
        await store.MigrateAsync(default);
        return (store, new SqliteMessageLogReader(Db));
    }

    private static readonly DateTimeOffset Wide0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Wide1 = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static MessageCommit Commit(string id, DateTimeOffset received, MessageOutcome outcome = MessageOutcome.Shadow, string? domain = "energy.example",
        string raw = "{\"kind\":\"bill\",\"title\":\"Power bill\",\"counterparty\":\"Energy Co\",\"due_date\":\"2027-01-12\",\"amount\":123.4}",
        ValidationStatus validation = ValidationStatus.Accepted, string key = "k") =>
        new(new ProcessedMessage("ms-personal", id, outcome, 0, null), received,
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", raw, "excerpt", validation, []), new ReminderCommit(key + id, ReminderStatus.Shadow, []))], domain);

    [Fact]
    public async Task The_sender_domain_is_saved_with_the_message_and_read_back_with_a_short_summary_of_the_item()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(Commit("m1", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero)), default);

        var page = await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 50), default);
        page.Total.ShouldBe(1);
        var row = page.Rows.Single();
        row.SenderDomain.ShouldBe("energy.example");
        row.AccountId.ShouldBe("ms-personal");
        row.Outcome.ShouldBe(MessageOutcome.Shadow);
        var item = row.Items.Single();
        (item.Kind, item.Counterparty, item.Amount, item.Date, item.Validation).ShouldBe(("bill", "Energy Co", "$123.40", "12/01/2027", ValidationStatus.Accepted));
    }

    [Fact]
    public async Task Rows_come_newest_first_and_the_date_range_is_inclusive_of_its_start_and_exclusive_of_its_end()
    {
        var (store, reader) = await Open();
        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        await store.CommitMessageAsync(Commit("before", day.AddSeconds(-1)), default);
        await store.CommitMessageAsync(Commit("start", day), default);
        await store.CommitMessageAsync(Commit("mid", day.AddHours(5)), default);
        await store.CommitMessageAsync(Commit("end", day.AddDays(1)), default);

        var page = await reader.ReadAsync(new MessageLogQuery(day, day.AddDays(1), 0, 50), default);
        page.Rows.Select(r => r.MessageId).ShouldBe(["mid", "start"]);
        page.Total.ShouldBe(2);
    }

    [Fact]
    public async Task Paging_returns_the_total_and_the_requested_slice()
    {
        var (store, reader) = await Open();
        for (var i = 0; i < 12; i++) await store.CommitMessageAsync(Commit($"m{i:D2}", new DateTimeOffset(2026, 12, 1, i, 0, 0, TimeSpan.Zero)), default);

        var second = await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 5, 5), default);
        second.Total.ShouldBe(12);
        second.Rows.Select(r => r.MessageId).ShouldBe(["m06", "m05", "m04", "m03", "m02"]);
        (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 100, 5), default)).Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_retry_that_lacks_a_domain_does_not_wipe_the_one_already_saved()
    {
        var (store, reader) = await Open();
        var at = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        await store.CommitMessageAsync(Commit("m1", at, MessageOutcome.Error, "energy.example") with { Items = [] }, default);
        await store.CommitMessageAsync(Commit("m1", at, MessageOutcome.Shadow, domain: null), default);
        (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single().SenderDomain.ShouldBe("energy.example");
    }

    [Fact]
    public async Task Rows_from_before_the_domain_column_read_back_as_not_recorded()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(Commit("m1", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), domain: null), default);
        (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single().SenderDomain.ShouldBeNull();
    }

    [Fact]
    public async Task Migration_three_adds_the_column_to_an_existing_version_two_database()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        await using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            c.Open();
            // Build a version 2 database: the first two migrations only.
            foreach (var sql in SqliteStateStore.Migrations.Take(2))
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            await using var v = c.CreateCommand();
            v.CommandText = "PRAGMA user_version = 2; INSERT INTO processed_messages (account_id, message_id, received_at, outcome, attempts, processed_at) VALUES ('a','old','2026-12-01T00:00:00.0000000+00:00','NoItems',0,'2026-12-01T00:00:00.0000000+00:00')";
            v.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = new SqliteStateStore(Db, _clock);
        await store.MigrateAsync(default);
        var row = (await new SqliteMessageLogReader(Db).ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single();
        row.MessageId.ShouldBe("old");
        row.SenderDomain.ShouldBeNull();
    }

    [Fact]
    public async Task The_reader_cannot_write_even_if_asked_to()
    {
        var (store, _) = await Open();
        await store.CommitMessageAsync(Commit("m1", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero)), default);

        // The same connection settings the reader uses refuse every write.
        var cs = new SqliteConnectionStringBuilder { DataSource = Db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        await using var conn = new SqliteConnection(cs);
        conn.Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM processed_messages";
        Should.Throw<SqliteException>(() => cmd.ExecuteNonQuery());

        SqliteMessageLogReaderSource().ShouldContain("SqliteOpenMode.ReadOnly");
        SqliteMessageLogReaderSource().ShouldContain("query_only = ON");
        new[] { "INSERT ", "UPDATE ", "DELETE ", "DROP ", "ALTER ", "CREATE " }
            .Where(w => StripComments(SqliteMessageLogReaderSource()).Contains(w, StringComparison.Ordinal)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_number_of_items_held_back_is_saved_so_it_outlives_the_extraction_rows()
    {
        var (store, reader) = await Open();
        var at = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        var accepted = new ItemCommit(new ExtractionRecord(0, "m", "v7", "{}", null, ValidationStatus.Accepted, []), new ReminderCommit("ka", ReminderStatus.Created, [], "evt"));
        var held = new ItemCommit(new ExtractionRecord(1, "m", "v7", "{}", null, ValidationStatus.Review, []), new ReminderCommit("kb", ReminderStatus.Review, []));
        await store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("ms-personal", "mixed", MessageOutcome.Written, 0, null), at, [accepted, held], "x.example"), default);
        await store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("ms-personal", "clean", MessageOutcome.Written, 0, null), at.AddHours(1), [accepted with { Reminder = new ReminderCommit("kc", ReminderStatus.Created, [], "e2") }], "x.example"), default);

        // Retention removes the extraction rows (90 days) long before the message row (365 days).
        await store.PurgeAsync(_clock.GetUtcNow().AddDays(200), extractionDays: 90, messageLogDays: 365, default);

        var rows = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 10), default)).Rows.ToDictionary(r => r.MessageId);
        rows["mixed"].Items.ShouldBeEmpty();
        rows["mixed"].ItemsWaiting.ShouldBe(1);
        rows["clean"].ItemsWaiting.ShouldBe(0);
        MessageStatus.Advice(rows["mixed"]).ShouldBe(ArchiveAdvice.Keep);
        MessageStatus.Advice(rows["clean"]).ShouldBe(ArchiveAdvice.Safe);
    }

    [Fact]
    public async Task A_database_that_is_not_a_database_is_a_real_fault_and_not_reported_as_starting_up()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        File.WriteAllText(Db, new string('x', 4096));
        var ex = await Should.ThrowAsync<SqliteException>(() => new SqliteMessageLogReader(Db).ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default));
        ex.SqliteErrorCode.ShouldBe(26);   // SQLITE_NOTADB
    }

    [Fact]
    public async Task A_missing_database_is_reported_as_not_ready_not_as_a_crash()
    {
        var reader = new SqliteMessageLogReader(_dir.File("nowhere/none.db"));
        await Should.ThrowAsync<MessageLogUnavailableException>(() => reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default));
    }

    [Fact]
    public async Task A_database_before_migration_is_reported_as_not_ready()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        await using (var c = new SqliteConnection($"Data Source={Db}")) { c.Open(); }
        SqliteConnection.ClearAllPools();
        await Should.ThrowAsync<MessageLogUnavailableException>(() => new SqliteMessageLogReader(Db).ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default));
    }

    [Fact]
    public void An_item_summary_keeps_only_a_few_short_clean_fields()
    {
        var hostile = "Evil\u0007Co\n" + new string('x', 500);
        var item = SqliteMessageLogReader.Summarise($"{{\"kind\":\"bill\",\"counterparty\":{System.Text.Json.JsonSerializer.Serialize(hostile)},\"amount\":\"not a number\",\"due_date\":\"someday\",\"body\":\"secret\"}}", ValidationStatus.Review);
        item.Counterparty.Length.ShouldBeLessThanOrEqualTo(61);
        item.Counterparty.ShouldNotContain("\u0007");
        item.Counterparty.ShouldNotContain("\n");
        item.Amount.ShouldBeNull();
        item.Date.ShouldBe("someday");
        item.Validation.ShouldBe(ValidationStatus.Review);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("\"text\"")]
    [InlineData("{}")]
    [InlineData("{\"counterparty\":5,\"amount\":{}}")]
    public void A_summary_never_throws_on_odd_model_output(string raw) =>
        Should.NotThrow(() => SqliteMessageLogReader.Summarise(raw, ValidationStatus.Accepted));

    [Fact]
    public void A_title_is_the_fallback_when_there_is_no_counterparty() =>
        SqliteMessageLogReader.Summarise("{\"kind\":\"appointment\",\"title\":\"Dentist\",\"start\":\"2027-01-15T10:30:00\"}", ValidationStatus.Accepted)
            .ShouldBe(new MessageLogItem("appointment", "Dentist", null, "15/01/2027 10:30", ValidationStatus.Accepted));

    private static string SqliteMessageLogReaderSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MailReminder.slnx"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "MailReminder.Infrastructure", "Persistence", "SqliteMessageLogReader.cs"));
    }

    private static string StripComments(string source) =>
        string.Join('\n', source.Split('\n').Where(l => !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("///")));
}
