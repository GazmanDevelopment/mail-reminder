using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using MailReminder.Infrastructure.Evaluation;

namespace MailReminder.Infrastructure.Tests;

public class ExpectedYamlLoaderTests
{
    private const string Sample = """
        # comment
        appt-01.eml:
          note: "Plain text"
          items:
            - kind: appointment
              start: "2027-01-15T10:30"
              end: "2027-01-15T11:30"
              location_contains: "12 Example"
              invite_spouse: true
              validation: review
              counterparty: "Bright Dental"
        bill-01.eml:
          items:
            - kind: bill
              due_date: "2027-01-15"
              amount: 1234.50
              reference: "INV-1"
        noise.eml:
          items: []
        invite.eml:
          outcome: skipped_native_invite
          today: "2026-12-10"
          items: []
        """;

    private static string[] Problems(string yaml) => Should.Throw<ExpectedFormatException>(() => ExpectedYamlLoader.Parse(yaml)).Problems.ToArray();

    [Fact]
    public void Parses_the_documented_format()
    {
        var files = ExpectedYamlLoader.Parse(Sample);
        files.Select(f => f.Name).ShouldBe(["appt-01.eml", "bill-01.eml", "invite.eml", "noise.eml"]);

        var appt = files[0].Items.Single();
        (appt.Kind, appt.Start, appt.End, appt.LocationContains, appt.InviteSpouse, appt.Validation, appt.Counterparty)
            .ShouldBe((ItemKind.Appointment, "2027-01-15T10:30", "2027-01-15T11:30", "12 Example", true, ValidationStatus.Review, "Bright Dental"));
        files[0].Note.ShouldBe("Plain text");

        var bill = files[1].Items.Single();
        (bill.Kind, bill.DueDate, bill.Amount, bill.Reference, bill.InviteSpouse, bill.Validation)
            .ShouldBe((ItemKind.Bill, "2027-01-15", 1234.50m, "INV-1", false, (ValidationStatus?)null));

        files[2].Outcome.ShouldBe(ExpectedOutcome.SkippedNativeInvite);
        files[2].Today.ShouldBe(new DateOnly(2026, 12, 10));
        files[3].Items.ShouldBeEmpty();
        files[3].Outcome.ShouldBe(ExpectedOutcome.Items);
    }

    [Fact]
    public void Unquoted_dates_are_accepted_as_text()
    {
        var f = ExpectedYamlLoader.Parse("a.eml:\n  items:\n    - kind: appointment\n      start: 2027-01-15T10:30\n").Single();
        f.Items.Single().Start.ShouldBe("2027-01-15T10:30");
    }

    [Fact] public void A_file_is_sorted_by_name_not_yaml_order() =>
        ExpectedYamlLoader.Parse("b.eml:\n  items: []\na.eml:\n  items: []\n").Select(f => f.Name).ShouldBe(["a.eml", "b.eml"]);

    [Fact] public void An_empty_document_has_no_entries() => ExpectedYamlLoader.Parse("").ShouldBeEmpty();

    [Theory]
    [InlineData("a.eml:\n  note: x\n", "'items' is required")]
    [InlineData("a.eml:\n  items:\n    - kind: meeting\n", "kind must be bill or appointment")]
    [InlineData("a.eml:\n  items:\n    - kind: bill\n", "a bill needs due_date")]
    [InlineData("a.eml:\n  items:\n    - kind: bill\n      due_date: \"2027-02-30\"\n", "due_date must be a real")]
    [InlineData("a.eml:\n  items:\n    - kind: bill\n      due_date: \"2027-01-15\"\n      start: \"2027-01-15T10:00\"\n", "bill must not have start")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n", "appointment needs start")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15 10:30\"\n", "start must be a real local time")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T25:00\"\n", "start must be a real local time")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n      due_date: \"2027-01-15\"\n", "must not have due_date")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n      end: \"2027-01-15T10:00\"\n", "end must be after start")]
    [InlineData("a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n      amount: 5\n", "amount only applies to bills")]
    [InlineData("a.eml:\n  items:\n    - kind: bill\n      due_date: \"2027-01-15\"\n      amount: -5\n", "amount must be positive")]
    [InlineData("a.eml:\n  items:\n    - kind: bill\n      due_date: \"2027-01-15\"\n      validation: rejected\n", "validation must be accepted or review")]
    [InlineData("a.eml:\n  outcome: maybe\n  items: []\n", "outcome must be")]
    [InlineData("a.eml:\n  today: \"10/12/2026\"\n  items: []\n", "today must be YYYY-MM-DD")]
    [InlineData("a.eml:\n  outcome: skipped_native_invite\n  items:\n    - kind: bill\n      due_date: \"2027-01-15\"\n", "should have items: []")]
    public void Reports_problems_with_the_file_name(string yaml, string expected)
    {
        var p = Problems(yaml);
        p.ShouldContain(x => x.Contains(expected) && x.StartsWith("a.eml"));
    }

    [Fact]
    public void Unknown_fields_are_errors_so_typos_do_not_pass_silently()
    {
        var ex = Should.Throw<ExpectedFormatException>(() => ExpectedYamlLoader.Parse("a.eml:\n  items:\n    - kind: bill\n      due_dat: \"2027-01-15\"\n"));
        ex.Message.ShouldContain("due_dat");
    }

    [Fact]
    public void Malformed_yaml_is_reported_with_a_line_number() =>
        Problems("a.eml:\n  items: [\n").Single().ShouldContain("line");

    [Fact]
    public void Collects_every_problem_in_one_pass()
    {
        var p = Problems("a.eml:\n  items:\n    - kind: bill\nb.eml:\n  note: x\n");
        p.Length.ShouldBe(2);
    }
}

public class RedactionTests
{
    private static readonly string Long = string.Concat(Enumerable.Repeat("filler words go here ", 80));

    [Fact]
    public void Never_returns_more_than_the_limit_plus_ellipses()
    {
        var text = Long + "Friday 15 January 2027" + Long;
        var s = Redaction.ExcerptAround(text, "Friday 15 January 2027");
        s.Replace("...", "").Length.ShouldBeLessThanOrEqualTo(Redaction.MaxExcerpt);
        s.ShouldContain("Friday 15 January 2027");
        s.ShouldStartWith("...");
        s.ShouldEndWith("...");
    }

    [Fact]
    public void Short_text_is_returned_whole_without_ellipses() =>
        Redaction.ExcerptAround("Pay by 15/01/2027 please.", "15/01/2027").ShouldBe("Pay by 15/01/2027 please.");

    [Fact]
    public void Matches_ignoring_case_and_whitespace() =>
        Redaction.ExcerptAround("Pay by FRIDAY\n  15 January.", "friday 15 january").ShouldContain("FRIDAY 15 January");

    [Fact]
    public void Date_at_the_very_start_or_end_is_still_centred_safely()
    {
        Redaction.ExcerptAround("15/01/2027 " + Long, "15/01/2027").ShouldStartWith("15/01/2027");
        Redaction.ExcerptAround(Long + " 15/01/2027", "15/01/2027").ShouldEndWith("15/01/2027");
    }

    [Theory]
    [InlineData(null, "(no date text)")]
    [InlineData("", "(no date text)")]
    [InlineData("not here", "(date text not found in source)")]
    public void Says_so_instead_of_printing_text_when_there_is_nothing_to_show(string? needle, string expected) =>
        Redaction.ExcerptAround("Some email body.", needle).ShouldBe(expected);

    [Fact]
    public void A_long_model_supplied_needle_is_capped_and_never_prints_the_whole_body()
    {
        var needle = new string('x', 2000);
        var s = Redaction.ExcerptAround("a " + needle + " b", needle);
        s.Replace("...", "").Length.ShouldBeLessThanOrEqualTo(Redaction.MaxExcerpt);
    }
}

public class EvalRunnerTests
{
    private sealed class FakeExtractor(Func<ExtractionInput, ExtractionResult> f) : IExtractor
    {
        public int Calls { get; private set; }
        public List<ExtractionInput> Inputs { get; } = [];
        public Task<ExtractionResult> ExtractAsync(ExtractionInput input, CancellationToken ct)
        {
            Calls++; Inputs.Add(input);
            return Task.FromResult(f(input));
        }
    }

    private static ServiceProvider Services(IExtractor extractor)
    {
        var json = """
        {
          "Worker": {"TimeZone": "Australia/Sydney"},
          "Ollama": {"BaseUrl": "http://ollama.example:11434", "Model": "m:latest"},
          "Calendar": {"AccountId": "x"},
          "Invitees": {
            "Spouse": {"Email": "partner@example.com", "Aliases": ["partner"], "AllowedKinds": ["appointment"]},
            "Work": {"Email": "", "WorkingHours": {"Days": ["Mon"]}},
            "TrustedSenders": ["@dentist.example"]
          }
        }
        """;
        var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build();
        var clock = new EvalClock();
        return new ServiceCollection()
            .AddSingleton(clock).AddSingleton<TimeProvider>(clock)
            .AddMailReminderCore(config)
            .AddSingleton(extractor)
            .AddTransient<EvalRunner>()
            .BuildServiceProvider();
    }

    private static ExtractedItem Appt(string start, string text, bool spouse = false, string? evidence = null) =>
        new(ItemKind.Appointment, "Dentist", "Bright Dental", null, start, null, false, "12 Example St", null, null, text, spouse, evidence, 0.95);

    private static void WriteEml(string path, string body, string from = "reception@dentist.example", bool calendar = false, DateTimeOffset? date = null)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("Bright Dental", from));
        m.To.Add(new MailboxAddress("Alex", "me@example.com"));
        m.Subject = "Booking";
        m.Date = date ?? new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.FromHours(11));
        var b = new BodyBuilder { TextBody = body };
        if (calendar) b.Attachments.Add("invite.ics", "BEGIN:VCALENDAR"u8.ToArray(), ContentType.Parse("text/calendar"));
        m.Body = b.ToMessageBody();
        m.WriteTo(path);
    }

    private static async Task<EvalSetResult> Run(TempDir dir, IExtractor ex)
    {
        using var sp = Services(ex);
        return await sp.GetRequiredService<EvalRunner>().RunSetAsync(dir.Path, null, default);
    }

    private static ExtractionResult Result(params ExtractedItem[] items) => new(items, "m", "v1", "{}");

    [Fact]
    public async Task Scores_a_correct_extraction_as_perfect()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "Your appointment is Friday 15 January 2027 at 10:30am.");
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n");

        var r = await Run(dir, new FakeExtractor(_ => Result(Appt("2027-01-15T10:30", "Friday 15 January 2027 at 10:30am"))));
        r.SetName.ShouldBe(Path.GetFileName(dir.Path));
        (r.Score.Precision, r.Score.Recall, r.Score.DateExactMatch, r.Score.SpouseFalsePositives).ShouldBe((1.0, 1.0, 1.0, 0));
        r.Score.Diffs.ShouldBeEmpty();
        r.Latencies.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Runs_the_validator_so_an_invented_date_is_rejected_and_not_counted_as_accepted()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "Your appointment is Friday 15 January 2027 at 10:30am.");
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n");

        // The model's source_date_text is not in the email, so the validator rejects the item.
        var r = await Run(dir, new FakeExtractor(_ => Result(Appt("2027-01-15T10:30", "20 February 2027"))));
        r.Score.Rejected.ShouldBe(1);
        r.Score.Recall.ShouldBe(0.0);
        r.Score.Accepted.ShouldBe(0);
    }

    [Fact]
    public async Task A_native_invite_is_skipped_without_calling_the_model()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("inv.eml"), "Invitation", calendar: true);
        File.WriteAllText(dir.File("expected.yaml"), "inv.eml:\n  outcome: skipped_native_invite\n  items: []\n");
        var ex = new FakeExtractor(_ => Result());
        var r = await Run(dir, ex);
        ex.Calls.ShouldBe(0);
        r.Score.OutcomeMismatches.ShouldBe(0);
    }

    [Fact]
    public async Task A_native_invite_that_was_expected_to_be_processed_is_a_mismatch()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("inv.eml"), "Invitation", calendar: true);
        File.WriteAllText(dir.File("expected.yaml"), "inv.eml:\n  items: []\n");
        (await Run(dir, new FakeExtractor(_ => Result()))).Score.OutcomeMismatches.ShouldBe(1);
    }

    [Fact]
    public async Task Extraction_failure_is_recorded_as_an_error_for_that_file_only()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "Appointment Friday 15 January 2027 at 10:30am.");
        WriteEml(dir.File("b.eml"), "Nothing here.");
        File.WriteAllText(dir.File("expected.yaml"),
            "a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\nb.eml:\n  items: []\n");
        var r = await Run(dir, new FakeExtractor(i => i.Mail.BodyText.StartsWith("Nothing") ? Result()
            : throw new ExtractionParseException("bad")));
        r.Score.Errors.ShouldBe(1);
        r.Score.Files.ShouldBe(2);
        r.Score.Diffs.Single().Name.ShouldBe("a.eml");
    }

    [Fact]
    public async Task A_corrupt_file_is_an_error_and_not_a_crash()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("bad.msg"), "this is not an outlook file");
        File.WriteAllText(dir.File("expected.yaml"), "bad.msg:\n  items: []\n");
        var r = await Run(dir, new FakeExtractor(_ => Result()));
        r.Score.Errors.ShouldBe(1);
    }

    [Fact]
    public async Task Warns_about_files_without_entries_and_entries_without_files()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "x");
        WriteEml(dir.File("extra.eml"), "x");
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items: []\nghost.eml:\n  items: []\n");
        var r = await Run(dir, new FakeExtractor(_ => Result()));
        r.Warnings.ShouldContain(w => w.StartsWith("extra.eml") && w.Contains("no entry"));
        r.Warnings.ShouldContain(w => w.StartsWith("ghost.eml") && w.Contains("no file"));
        r.Score.Files.ShouldBe(1);
    }

    [Fact]
    public async Task Today_comes_from_the_email_date_header_and_can_be_overridden()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "x", date: new DateTimeOffset(2026, 12, 9, 23, 30, 0, TimeSpan.FromHours(11)));
        WriteEml(dir.File("b.eml"), "x", date: new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.FromHours(11)));
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items: []\nb.eml:\n  today: \"2026-12-20\"\n  items: []\n");
        var ex = new FakeExtractor(_ => Result());
        await Run(dir, ex);
        ex.Inputs[0].Today.ShouldBe(new DateOnly(2026, 12, 9));   // local date, not the UTC date
        ex.Inputs[1].Today.ShouldBe(new DateOnly(2026, 12, 20));
    }

    [Fact]
    public async Task Corpus_mail_is_treated_as_verified_so_the_invite_rules_can_be_measured()
    {
        MailItem? seen = null;
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "Appointment Friday 15 January 2027 at 10:30am.");
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-15T10:30\"\n");
        await Run(dir, new FakeExtractor(i => { seen = i.Mail; return Result(Appt("2027-01-15T10:30", "Friday 15 January 2027 at 10:30am")); }));
        seen!.SenderAuthenticated.ShouldBe(true);
    }

    [Fact]
    public async Task Counts_a_spouse_false_positive_end_to_end()
    {
        using var dir = new TempDir();
        WriteEml(dir.File("a.eml"), "Appointment Saturday 16 January 2027 at 10:30am. Bring your partner.");
        File.WriteAllText(dir.File("expected.yaml"), "a.eml:\n  items:\n    - kind: appointment\n      start: \"2027-01-16T10:30\"\n      invite_spouse: false\n");
        var r = await Run(dir, new FakeExtractor(_ => Result(Appt("2027-01-16T10:30", "Saturday 16 January 2027 at 10:30am", spouse: true, evidence: "your partner"))));
        r.Score.SpouseFalsePositives.ShouldBe(1);
    }

    [Fact]
    public void Finds_every_folder_that_holds_an_expected_yaml()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File("real")); Directory.CreateDirectory(dir.File("synthetic")); Directory.CreateDirectory(dir.File("other"));
        File.WriteAllText(dir.File("real/expected.yaml"), "");
        File.WriteAllText(dir.File("synthetic/expected.yaml"), "");
        EvalRunner.FindSetDirectories(dir.Path).Select(Path.GetFileName).ShouldBe(["real", "synthetic"]);
    }
}
