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

    // ---- sender and subject (migration 4) and the retention that blanks them ----
    private static MessageCommit WithDetails(MessageCommit c, string sender = "Bright Dental <reception@dentist.example>", string subject = "Your appointment") =>
        c with { SenderDisplay = sender, Subject = subject };

    [Fact]
    public async Task The_sender_and_subject_are_saved_and_read_back_with_the_row()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(WithDetails(Commit("m1", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero))), default);

        var row = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single();
        (row.Sender, row.Subject).ShouldBe(("Bright Dental <reception@dentist.example>", "Your appointment"));
    }

    [Fact]
    public async Task A_retry_without_details_does_not_wipe_the_ones_already_saved()
    {
        var (store, reader) = await Open();
        var at = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        await store.CommitMessageAsync(WithDetails(Commit("m1", at, MessageOutcome.Error)) with { Items = [] }, default);
        await store.CommitMessageAsync(Commit("m1", at, MessageOutcome.Shadow), default);

        var row = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single();
        (row.Sender, row.Subject, row.Outcome).ShouldBe(("Bright Dental <reception@dentist.example>", "Your appointment", MessageOutcome.Shadow));
    }

    [Fact]
    public async Task Retention_blanks_the_sender_and_subject_after_the_detail_days_but_keeps_the_row()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(WithDetails(Commit("m1", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero))), default);   // processed 10/12 01:00

        // 29 days later: nothing blanked yet
        (await store.PurgeAsync(_clock.GetUtcNow().AddDays(29), 90, 365, 30, default)).ShouldBe(0);
        (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single().Subject.ShouldBe("Your appointment");

        // 31 days later: the text is gone, the row (the "already processed" marker), its domain and its item are not
        (await store.PurgeAsync(_clock.GetUtcNow().AddDays(31), 90, 365, 30, default)).ShouldBe(1);
        var row = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single();
        (row.Sender, row.Subject).ShouldBe((null, null));
        row.SenderDomain.ShouldBe("energy.example");
        row.Items.Count.ShouldBe(1);
        (await store.GetMessageAsync("ms-personal", "m1", default)).ShouldNotBeNull();   // still known as processed, so it is never run through the model twice

        // a second purge has nothing more to do
        (await store.PurgeAsync(_clock.GetUtcNow().AddDays(32), 90, 365, 30, default)).ShouldBe(0);
    }

    [Fact]
    public async Task The_detail_days_setting_decides_the_cut_and_only_older_rows_lose_their_text()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(WithDetails(Commit("old", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)), subject: "old one"), default);
        _clock.Now = _clock.Now.AddDays(10);
        await store.CommitMessageAsync(WithDetails(Commit("new", new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero)), subject: "new one"), default);

        // 12 days after the second message, 22 after the first: a 15-day setting blanks only the first
        await store.PurgeAsync(_clock.GetUtcNow().AddDays(12), 90, 365, 15, default);
        var rows = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.ToDictionary(r => r.MessageId);
        (rows["old"].Subject, rows["new"].Subject).ShouldBe((null, "new one"));
    }

    [Fact]
    public async Task Migration_four_adds_the_sender_and_subject_columns_to_a_version_three_database()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        await using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            c.Open();
            foreach (var sql in SqliteStateStore.Migrations.Take(3))
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            await using var v = c.CreateCommand();
            v.CommandText = "PRAGMA user_version = 3; INSERT INTO processed_messages (account_id, message_id, received_at, outcome, attempts, processed_at, sender_domain) VALUES ('a','old','2026-12-01T00:00:00.0000000+00:00','NoItems',0,'2026-12-01T00:00:00.0000000+00:00','legacy.example')";
            v.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = new SqliteStateStore(Db, _clock);
        await store.MigrateAsync(default);
        var row = (await new SqliteMessageLogReader(Db).ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 5), default)).Rows.Single();
        (row.MessageId, row.SenderDomain, row.Sender, row.Subject).ShouldBe(("old", "legacy.example", null, null));
    }

    // ---- repeats (migration 5) ----
    private static MessageCommit Repeat(string id, DateTimeOffset received, string? duplicateOf, ItemMatch? match = null, string key = "k", ReminderStatus status = ReminderStatus.Shadow, string? eventId = null) =>
        new(new ProcessedMessage("ms-personal", id, MessageOutcome.Shadow, 0, null), received,
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{\"kind\":\"appointment\",\"counterparty\":\"TGI Fridays\",\"start\":\"2027-01-15T18:30\"}", "x", ValidationStatus.Accepted, [], duplicateOf),
                duplicateOf is null ? new ReminderCommit(key + id, status, [], eventId, null, match) : null)], "restaurant.example");

    [Fact]
    public async Task An_item_that_repeats_an_earlier_one_is_flagged_when_read_back()
    {
        var (store, reader) = await Open();
        var at = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        await store.CommitMessageAsync(Repeat("first", at, null), default);
        await store.CommitMessageAsync(Repeat("second", at.AddMinutes(20), "kfirst"), default);
        await store.CommitMessageAsync(Repeat("third", at.AddMinutes(30), "calendar"), default);

        var rows = (await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 10), default)).Rows.ToDictionary(r => r.MessageId);
        rows["first"].Items.Single().IsRepeat.ShouldBeFalse();
        rows["second"].Items.Single().IsRepeat.ShouldBeTrue();
        rows["third"].Items.Single().IsRepeat.ShouldBeTrue();
    }

    [Fact]
    public async Task Candidates_are_the_saved_reminders_of_that_kind_inside_the_time_range_that_are_created_or_shadow_and_carry_match_data()
    {
        var (store, _) = await Open();
        var at = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero);
        ItemMatch Appt(string when, string party = "tgi fridays") => new(ItemKind.Appointment, party, when);
        await store.CommitMessageAsync(Repeat("inside", at, null, Appt("2027-01-15T18:30"), eventId: "ev1", status: ReminderStatus.Created), default);
        await store.CommitMessageAsync(Repeat("edge", at, null, Appt("2027-01-15T19:00")), default);
        await store.CommitMessageAsync(Repeat("outside", at, null, Appt("2027-01-15T19:01")), default);
        await store.CommitMessageAsync(Repeat("review", at, null, Appt("2027-01-15T18:30"), status: ReminderStatus.Review), default);
        await store.CommitMessageAsync(Repeat("nomatch", at, null, match: null), default);   // saved without match data (older rows look like this)
        await store.CommitMessageAsync(Repeat("bill", at, null, new ItemMatch(ItemKind.Bill, "energy co", "2027-01-15T18:30", "10.00", "inv1")), default);

        var found = await store.GetReminderCandidatesAsync(ItemKind.Appointment, "2027-01-15T18:00", "2027-01-15T19:00", default);

        found.Select(f => f.DedupeKey).ShouldBe(["kinside", "kedge"], ignoreOrder: true);
        var inside = found.Single(f => f.DedupeKey == "kinside");
        (inside.Status, inside.GraphEventId, inside.IsWritten, inside.Match).ShouldBe((ReminderStatus.Created, "ev1", true, Appt("2027-01-15T18:30")));
        var bills = await store.GetReminderCandidatesAsync(ItemKind.Bill, "2027-01-15T00:00", "2027-01-15T23:59", default);
        bills.Single().Match.ShouldBe(new ItemMatch(ItemKind.Bill, "energy co", "2027-01-15T18:30", "10.00", "inv1"));
    }

    [Fact]
    public async Task Migration_five_adds_the_match_columns_to_a_version_four_database_and_old_rows_are_simply_not_candidates()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Db)!);
        await using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            c.Open();
            foreach (var sql in SqliteStateStore.Migrations.Take(4))
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            await using var v = c.CreateCommand();
            v.CommandText = "PRAGMA user_version = 4; INSERT INTO extractions (account_id, message_id, item_index, model, prompt_version, raw_json, validation, created_at) VALUES ('a','old',0,'m','v','{}','Accepted','2026-12-01T00:00:00.0000000+00:00'); INSERT INTO reminders (dedupe_key, extraction_id, status, created_at, updated_at) VALUES ('oldkey', 1, 'Shadow', '2026-12-01T00:00:00.0000000+00:00', '2026-12-01T00:00:00.0000000+00:00')";
            v.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = new SqliteStateStore(Db, _clock);
        await store.MigrateAsync(default);
        (await store.GetReminderCandidatesAsync(ItemKind.Appointment, "0000", "9999", default)).ShouldBeEmpty();   // present, but with nothing to compare
        (await store.GetReminderAsync("oldkey", default)).ShouldNotBeNull();
        await store.CommitMessageAsync(Repeat("new", new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), null, new ItemMatch(ItemKind.Appointment, "x y", "2027-01-15T10:00")), default);
        (await store.GetReminderCandidatesAsync(ItemKind.Appointment, "2027-01-15T00:00", "2027-01-15T23:59", default)).Count.ShouldBe(1);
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
        await store.PurgeAsync(_clock.GetUtcNow().AddDays(200), extractionDays: 90, messageLogDays: 365, messageDetailDays: 30, default);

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

    // ---- filters ----
    private async Task<SqliteMessageLogReader> Filterable()
    {
        var (store, reader) = await Open();
        var day = new DateTimeOffset(2026, 12, 5, 2, 0, 0, TimeSpan.Zero);
        async Task Add(string id, MessageOutcome outcome, string? sender, string? subject, string? domain = "x.example", string account = "ms-personal", int hours = 0)
        {
            var c = WithDetails(Commit(id, day.AddHours(hours), outcome, domain), sender!, subject!);
            c = c with { Message = c.Message with { AccountId = account }, SenderDisplay = sender, Subject = subject };
            await store.CommitMessageAsync(c, default);
        }
        await Add("dentist", MessageOutcome.Shadow, "Bright Dental <reception@dentist.example>", "Your appointment on Friday", "dentist.example", hours: 1);
        await Add("energy", MessageOutcome.Written, "Energy Co <bills@energy.example>", "Your bill is ready", "energy.example", hours: 2);
        await Add("promo", MessageOutcome.SkippedFilter, "Shop 100% Off <deals@shop.example>", "Sale_now on", "shop.example", account: "gmail", hours: 3);
        await Add("broken", MessageOutcome.Error, "Water Co <a@water.example>", "Notice", "water.example", account: "gmail", hours: 4);
        await Add("old", MessageOutcome.NoItems, null, null, "legacy.example", hours: 5);   // from before senders were saved, or after retention blanked them
        return reader;
    }

    private static MessageLogQuery Q(MessageFilter f, int take = 50, InviteSwitches? switches = null) => new(Wide0, Wide1, 0, take, f, switches);
    private static string[] Ids(MessageLogPage p) => [.. p.Rows.Select(r => r.MessageId).OrderBy(x => x, StringComparer.Ordinal)];

    [Fact]
    public async Task No_filter_or_an_empty_one_returns_everything()
    {
        var reader = await Filterable();
        Ids(await reader.ReadAsync(Q(new MessageFilter()), default)).ShouldBe(["broken", "dentist", "energy", "old", "promo"]);
        Ids(await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 50), default)).Length.ShouldBe(5);
    }

    [Theory]
    [InlineData("bright", "dentist")]                  // the name, any capitals
    [InlineData("BILLS@energy", "energy")]             // the address
    [InlineData("reception@dentist.example", "dentist")]
    [InlineData("legacy", "old")]                      // the domain, for a row with no saved sender
    [InlineData("example", "broken,dentist,energy,old,promo")]
    [InlineData("nobody", "")]
    public async Task The_sender_filter_matches_part_of_the_name_address_or_domain(string text, string expected)
    {
        var reader = await Filterable();
        var page = await reader.ReadAsync(Q(new MessageFilter(Sender: text)), default);
        string.Join(",", Ids(page)).ShouldBe(expected);
        page.Total.ShouldBe(expected.Length == 0 ? 0 : expected.Split(',').Length);
    }

    [Theory]
    [InlineData("friday", "dentist")]
    [InlineData("YOUR", "dentist,energy")]
    [InlineData("zzz", "")]
    public async Task The_subject_filter_matches_part_of_the_subject(string text, string expected)
    {
        var reader = await Filterable();
        string.Join(",", Ids(await reader.ReadAsync(Q(new MessageFilter(Subject: text)), default))).ShouldBe(expected);
    }

    [Theory]
    [InlineData(StatusGroup.EventCreated, "energy")]
    [InlineData(StatusGroup.Shadow, "dentist")]
    [InlineData(StatusGroup.NothingToDo, "old,promo")]
    [InlineData(StatusGroup.Failed, "broken")]
    [InlineData(StatusGroup.NeedsYou, "")]
    public async Task The_status_filter_covers_every_outcome_in_the_group(StatusGroup group, string expected)
    {
        var reader = await Filterable();
        string.Join(",", Ids(await reader.ReadAsync(Q(new MessageFilter(Status: group)), default))).ShouldBe(expected);
    }

    [Fact]
    public async Task An_outcome_the_list_cannot_name_shows_as_failed_and_so_the_failed_filter_finds_it()
    {
        var reader = await Filterable();
        SqliteConnection.ClearAllPools();
        await using (var c = new SqliteConnection($"Data Source={Db}"))
        {
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO processed_messages (account_id, message_id, received_at, outcome, attempts, processed_at) VALUES ('ms-personal','strange','2026-12-05T08:00:00.0000000+00:00','FromANewerBuild',0,'2026-12-05T08:00:00.0000000+00:00')";
            await cmd.ExecuteNonQueryAsync();
        }
        var failed = await reader.ReadAsync(Q(new MessageFilter(Status: StatusGroup.Failed)), default);
        Ids(failed).ShouldBe(["broken", "strange"]);
        failed.Rows.Single(r => r.MessageId == "strange").Outcome.ShouldBe(MessageOutcome.Error);
        Ids(await reader.ReadAsync(Q(new MessageFilter(Status: StatusGroup.Shadow)), default)).ShouldBe(["dentist"]);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\u202E\u200B")]
    [InlineData(null)]
    public void Text_that_is_empty_after_cleaning_is_no_filter_at_all(string? typed) => MessageFilter.CleanText(typed).ShouldBeNull();

    [Fact]
    public void Cleaning_never_gives_an_empty_string_an_ellipsis_on_its_own_is_just_that_text()
    {
        MessageFilter.CleanText("…").ShouldBe("…");
        MessageFilter.CleanText("……").ShouldBe("……");
    }

    [Fact]
    public void Long_filter_text_is_cut_at_a_hundred_characters_without_an_added_ellipsis_or_a_split_emoji()
    {
        MessageFilter.CleanText(new string('a', 100)).ShouldBe(new string('a', 100));
        MessageFilter.CleanText(new string('a', 101)).ShouldBe(new string('a', 100));
        MessageFilter.CleanText(new string('a', 500)).ShouldBe(new string('a', 100));
        MessageFilter.CleanText(new string('a', 99) + "😀😀").ShouldBe(new string('a', 99));   // the emoji would be cut in half, so it goes whole
        MessageFilter.CleanText("  water \r\n co ").ShouldBe("water co");
        MessageFilter.CleanText("wait…").ShouldBe("wait…");   // an ellipsis the person typed is theirs
    }

    [Fact]
    public void Every_outcome_belongs_to_exactly_one_status_group()
    {
        var all = Enum.GetValues<StatusGroup>().SelectMany(MessageStatus.Outcomes).ToList();
        all.Order().ShouldBe(Enum.GetValues<MessageOutcome>().Order());
    }

    [Fact]
    public async Task The_account_filter_is_exact_and_the_page_lists_every_account_whatever_the_filter()
    {
        var reader = await Filterable();
        var page = await reader.ReadAsync(Q(new MessageFilter(Account: "gmail")), default);
        Ids(page).ShouldBe(["broken", "promo"]);
        page.Accounts.ShouldBe(["gmail", "ms-personal"]);
        Ids(await reader.ReadAsync(Q(new MessageFilter(Account: "gma")), default)).ShouldBeEmpty();   // not a "contains"
    }

    [Fact]
    public async Task Filters_combine_with_each_other_and_with_the_dates_and_the_total_and_paging_follow_the_filtered_set()
    {
        var reader = await Filterable();
        Ids(await reader.ReadAsync(Q(new MessageFilter(Account: "gmail", Status: StatusGroup.Failed)), default)).ShouldBe(["broken"]);
        Ids(await reader.ReadAsync(Q(new MessageFilter(Account: "ms-personal", Status: StatusGroup.Failed)), default)).ShouldBeEmpty();
        Ids(await reader.ReadAsync(Q(new MessageFilter(Sender: "co", Subject: "bill")), default)).ShouldBe(["energy"]);

        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        (await reader.ReadAsync(new MessageLogQuery(day.AddYears(-1), day.AddDays(-1), 0, 50, new MessageFilter(Sender: "example")), default)).Total.ShouldBe(0);

        var first = await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 0, 2, new MessageFilter(Sender: "example")), default);
        var second = await reader.ReadAsync(new MessageLogQuery(Wide0, Wide1, 2, 2, new MessageFilter(Sender: "example")), default);
        (first.Total, first.Rows.Count, second.Rows.Count).ShouldBe((5, 2, 2));
        first.Rows.Select(r => r.MessageId).Concat(second.Rows.Select(r => r.MessageId)).Distinct().Count().ShouldBe(4);
    }

    [Theory]
    [InlineData("%", "promo")]            // only the message that really has a percent sign
    [InlineData("_", "promo")]            // only the one that really has an underscore (in the subject, below)
    [InlineData("100%", "promo")]
    [InlineData("\\", "")]                // a backslash is just a character
    [InlineData("'", "")]
    [InlineData("'; DROP TABLE processed_messages; --", "")]
    [InlineData("%' OR '1'='1", "")]
    public async Task What_is_typed_is_plain_text_never_a_pattern_or_sql(string text, string expected)
    {
        var reader = await Filterable();
        var viaSender = await reader.ReadAsync(Q(new MessageFilter(Sender: text)), default);
        var viaSubject = await reader.ReadAsync(Q(new MessageFilter(Subject: text)), default);
        // "%" is in a sender and "_" in a subject; each is found only in the field that holds it.
        var found = Ids(viaSender).Concat(Ids(viaSubject)).Distinct().Order().ToArray();
        string.Join(",", found).ShouldBe(expected);
        Ids(await reader.ReadAsync(Q(new MessageFilter()), default)).Length.ShouldBe(5);   // and the table is still there
    }

    [Fact]
    public async Task The_filter_cannot_write_anything_the_reader_stays_read_only()
    {
        var reader = await Filterable();
        await reader.ReadAsync(Q(new MessageFilter(Sender: "x'); DELETE FROM processed_messages; --")), default);
        Ids(await reader.ReadAsync(Q(new MessageFilter()), default)).Length.ShouldBe(5);
    }

    // ---- who is invited (the Work and Spouse columns, and the "Others invited" filter) ----
    private static MessageCommit WithReminder(string id, ReminderStatus status, InviteRole[] resolved, InviteRole[]? invited, string key = "r") =>
        new(new ProcessedMessage("ms-personal", id, MessageOutcome.Shadow, 0, null), new DateTimeOffset(2026, 12, 5, 2, 0, 0, TimeSpan.Zero),
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{\"kind\":\"bill\",\"counterparty\":\"Co\"}", "x", ValidationStatus.Accepted, []),
                new ReminderCommit(key + id, status, resolved, status == ReminderStatus.Created ? "evt-" + id : null, invited))], "x.example");

    private async Task<SqliteMessageLogReader> WithInvites()
    {
        var (store, reader) = await Open();
        InviteRole[] w = [InviteRole.Work], sp = [InviteRole.Spouse], both = [InviteRole.Work, InviteRole.Spouse];
        await store.CommitMessageAsync(WithReminder("shadow-work", ReminderStatus.Shadow, w, null), default);
        await store.CommitMessageAsync(WithReminder("shadow-both", ReminderStatus.Shadow, both, null), default);
        await store.CommitMessageAsync(WithReminder("shadow-none", ReminderStatus.Shadow, [], null), default);
        await store.CommitMessageAsync(WithReminder("live-spouse", ReminderStatus.Created, sp, sp), default);
        await store.CommitMessageAsync(WithReminder("live-off", ReminderStatus.Created, w, []), default);          // chosen, but switched off
        await store.CommitMessageAsync(WithReminder("live-unknown", ReminderStatus.Created, w, null), default);     // not recorded
        await store.CommitMessageAsync(Commit("noreminder", new DateTimeOffset(2026, 12, 5, 2, 0, 0, TimeSpan.Zero), MessageOutcome.NoItems) with { Items = [] }, default);
        return reader;
    }

    private static InviteState State(MessageLogPage page, string id, InviteRole role) => MessageInvites.For(page.Rows.Single(r => r.MessageId == id), role);

    [Theory]
    [InlineData(SuggestReason.None)]
    [InlineData(SuggestReason.SenderNotVerified)]
    [InlineData(SuggestReason.SenderNotTrusted)]
    [InlineData(SuggestReason.SenderNotTrusted | SuggestReason.SenderNotVerified)]
    public async Task Why_a_spouse_was_only_suggested_is_saved_and_read_back(SuggestReason why)
    {
        var (store, reader) = await Open();
        var c = WithReminder("m1", ReminderStatus.Shadow, [], null);
        c = c with { Items = [c.Items[0] with { Reminder = c.Items[0].Reminder! with { SuggestWhy = why } }] };
        await store.CommitMessageAsync(c, default);

        var row = (await reader.ReadAsync(Q(new MessageFilter()), default)).Rows.Single();
        row.Items.Single().Invites!.SuggestWhy.ShouldBe(why);
        MessageInvites.For(row, InviteRole.Spouse).ShouldBe(why == SuggestReason.None ? InviteState.NotInvited : InviteState.Suggested);
        MessageInvites.For(row, InviteRole.Work).ShouldBe(InviteState.NotInvited);   // only the spouse is ever suggested
    }

    [Fact]
    public async Task A_reminder_saved_without_a_reason_reads_back_as_having_none()
    {
        var (store, reader) = await Open();
        await store.CommitMessageAsync(WithReminder("old", ReminderStatus.Shadow, [], null), default);   // suggest_why stays NULL
        (await reader.ReadAsync(Q(new MessageFilter()), default)).Rows.Single().Items.Single().Invites!.SuggestWhy.ShouldBe(SuggestReason.None);
    }

    [Fact]
    public async Task What_each_reminder_says_about_invites_is_read_back_with_its_item()
    {
        var page = await (await WithInvites()).ReadAsync(Q(new MessageFilter()), default);

        State(page, "shadow-work", InviteRole.Work).ShouldBe(InviteState.WouldInvite);
        State(page, "shadow-work", InviteRole.Spouse).ShouldBe(InviteState.NotInvited);
        State(page, "shadow-both", InviteRole.Spouse).ShouldBe(InviteState.WouldInvite);
        State(page, "shadow-none", InviteRole.Work).ShouldBe(InviteState.NotInvited);
        State(page, "live-spouse", InviteRole.Spouse).ShouldBe(InviteState.Invited);
        State(page, "live-spouse", InviteRole.Work).ShouldBe(InviteState.NotInvited);
        State(page, "live-off", InviteRole.Work).ShouldBe(InviteState.SwitchedOff);
        State(page, "live-unknown", InviteRole.Work).ShouldBe(InviteState.Unknown);
        State(page, "noreminder", InviteRole.Work).ShouldBe(InviteState.None);
    }

    [Theory]
    [InlineData(InviteFilter.Anyone, "live-spouse,shadow-both,shadow-work")]    // invited now, or would be; a switched-off role does not count
    [InlineData(InviteFilter.Work, "shadow-both,shadow-work")]
    [InlineData(InviteFilter.Spouse, "live-spouse,shadow-both")]
    public async Task The_invite_filter_finds_emails_where_that_person_is_or_would_be_invited(InviteFilter filter, string expected)
    {
        var page = await (await WithInvites()).ReadAsync(Q(new MessageFilter(Invite: filter)), default);
        string.Join(",", Ids(page)).ShouldBe(expected);
    }

    [Fact]
    public async Task The_filter_agrees_with_the_columns_so_unrecorded_and_switched_off_rows_are_not_matches()
    {
        var reader = await WithInvites();
        var all = await reader.ReadAsync(Q(new MessageFilter()), default);
        foreach (var role in new[] { InviteRole.Work, InviteRole.Spouse })
        {
            var expected = all.Rows.Where(r => MessageInvites.For(r, role) is InviteState.Invited or InviteState.WouldInvite).Select(r => r.MessageId).Order(StringComparer.Ordinal);
            var found = await reader.ReadAsync(Q(new MessageFilter(Invite: role == InviteRole.Work ? InviteFilter.Work : InviteFilter.Spouse)), default);
            Ids(found).ShouldBe(expected);
        }
        Ids(await reader.ReadAsync(Q(new MessageFilter(Invite: InviteFilter.Anyone)), default)).ShouldNotContain("live-unknown");
        Ids(await reader.ReadAsync(Q(new MessageFilter(Invite: InviteFilter.Anyone)), default)).ShouldNotContain("live-off");
    }

    [Theory]
    [InlineData(false, true, InviteFilter.Work, "")]                                         // work is off: nothing "would" invite them
    [InlineData(false, true, InviteFilter.Anyone, "live-spouse,shadow-both")]                // only the spouse counts in shadow, plus the real spouse invite
    [InlineData(true, false, InviteFilter.Spouse, "live-spouse")]                           // spouse off: the shadow rows no longer match, the real invite still does
    [InlineData(false, false, InviteFilter.Anyone, "live-spouse")]
    public async Task The_filter_follows_the_settings_in_shadow_mode_exactly_as_the_columns_do(bool work, bool spouse, InviteFilter filter, string expected)
    {
        var reader = await WithInvites();
        var switches = new InviteSwitches(work, spouse);
        var page = await reader.ReadAsync(Q(new MessageFilter(Invite: filter), switches: switches), default);
        Ids(page).ShouldBe(expected.Length == 0 ? [] : expected.Split(','));

        // and always the same rows as the columns say
        var all = await reader.ReadAsync(Q(new MessageFilter()), default);
        var roles = filter switch { InviteFilter.Work => new[] { InviteRole.Work }, InviteFilter.Spouse => [InviteRole.Spouse], _ => [InviteRole.Work, InviteRole.Spouse] };
        var byColumns = all.Rows.Where(r => roles.Any(role => MessageInvites.For(r, role, switches) is InviteState.Invited or InviteState.WouldInvite)).Select(r => r.MessageId).Order(StringComparer.Ordinal);
        Ids(page).ShouldBe(byColumns);
    }

    [Fact]
    public async Task A_message_saved_twice_is_judged_by_its_newest_extraction_in_the_list_and_in_the_filter()
    {
        var (store, reader) = await Open();
        // first save: the reminder (and its invite) hangs on the first extraction
        await store.CommitMessageAsync(WithReminder("twice", ReminderStatus.Shadow, [InviteRole.Work], null), default);
        // saved again (re-processed): the same item comes back as a repeat, with no reminder of its own
        var again = WithReminder("twice", ReminderStatus.Shadow, [InviteRole.Work], null);
        again = again with { Items = [again.Items[0] with { Reminder = null, Extraction = again.Items[0].Extraction with { DuplicateOf = "earlier" } }] };
        await store.CommitMessageAsync(again, default);

        var row = (await reader.ReadAsync(Q(new MessageFilter()), default)).Rows.Single();
        row.Items.Single().IsRepeat.ShouldBeTrue();
        MessageInvites.For(row, InviteRole.Work).ShouldBe(InviteState.None);   // what the list shows ...
        Ids(await reader.ReadAsync(Q(new MessageFilter(Invite: InviteFilter.Work)), default)).ShouldBeEmpty();   // ... is what the filter uses
    }

    [Fact]
    public async Task The_filter_combines_with_the_others_and_never_treats_typed_text_as_sql()
    {
        var reader = await WithInvites();
        Ids(await reader.ReadAsync(Q(new MessageFilter(Invite: InviteFilter.Work, Status: StatusGroup.Shadow)), default)).ShouldBe(["shadow-both", "shadow-work"]);
        Ids(await reader.ReadAsync(Q(new MessageFilter(Invite: InviteFilter.Spouse, Sender: "nobody")), default)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("[]", "")]
    [InlineData("[\"work\"]", "Work")]
    [InlineData("[\"WORK\",\"spouse\",\"work\"]", "Work,Spouse")]
    [InlineData("[\"work\",\"cat\",\"1\",\"\",null]", "Work")]   // unknown names, numbers, blanks and nulls are skipped
    [InlineData("not json", null)]
    [InlineData("{\"a\":1}", null)]
    public void Stored_role_lists_are_read_defensively(string? json, string? expected) =>
        (SqliteMessageLogReader.Roles(json) is { } r ? string.Join(",", r) : null).ShouldBe(expected);

    private static string StripComments(string source) =>
        string.Join('\n', source.Split('\n').Where(l => !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("///")));
}
