using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Logging;
using MailReminder.Infrastructure.Persistence;
using Serilog.Events;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MailReminder.Infrastructure.Tests;

/// <summary>A runner that never starts a process. It plays pdftoppm (writing page images) and tesseract (returning text).</summary>
public sealed class FakeRunner : IProcessRunner
{
    public record Call(string File, IReadOnlyList<string> Args, TimeSpan Timeout, int MaxOutput);

    public List<Call> Calls { get; } = [];
    public int Pages { get; set; } = 2;
    public Func<string, ProcessResult>? Render { get; set; }                  // tool name -> result override for pdftoppm
    public Func<int, ProcessResult>? Read { get; set; }                        // 1-based tesseract call number -> result
    public string? Folder { get; private set; }
    public bool InputExistedWhenRendering { get; private set; }

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, int maxOutputChars)
    {
        Calls.Add(new Call(fileName, arguments.ToList(), timeout, maxOutputChars));
        if (fileName == "pdftoppm")
        {
            var input = arguments[^2];
            var prefix = arguments[^1];
            Folder = Path.GetDirectoryName(prefix);
            InputExistedWhenRendering = File.Exists(input);
            if (Render?.Invoke(fileName) is { } r) return r;
            for (var i = 1; i <= Pages; i++) File.WriteAllBytes($"{prefix}-{i:00}.png", [1, 2, 3]);
            return new ProcessResult(0, "", false, false);
        }
        var n = Calls.Count(c => c.File == "tesseract");
        return Read?.Invoke(n) ?? new ProcessResult(0, $"text of page {n}\n", false, false);
    }
}

public sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Warnings { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
    {
        if (level >= LogLevel.Warning) Warnings.Add(formatter(state, ex));
    }
}

public class PdfOcrTests
{
    private static PdfOcr Ocr(FakeRunner runner, Action<OcrOptions>? tweak = null, ILogger<PdfOcr>? log = null)
    {
        var o = new OcrOptions();
        tweak?.Invoke(o);
        return new PdfOcr(runner, Options.Create(o), log ?? NullLogger<PdfOcr>.Instance);
    }

    private static readonly byte[] SomePdf = "%PDF-1.4 not really"u8.ToArray();

    [Fact]
    public void Pages_are_read_in_order_and_joined()
    {
        var runner = new FakeRunner { Pages = 3 };
        Ocr(runner).Extract(SomePdf).ShouldBe("text of page 1\ntext of page 2\ntext of page 3");
    }

    [Fact]
    public void Pages_are_read_in_numeric_order_even_when_the_renderer_does_not_pad_the_numbers()
    {
        var order = new List<string>();
        // pdftoppm "wrote" page-2, page-10, page-1 (unpadded): reading must go 1, 2, 10.
        var ocr = new PdfOcr(new OrderingRunner(order), Options.Create(new OcrOptions { MaxPages = 20 }), NullLogger<PdfOcr>.Instance);
        ocr.Extract(SomePdf);
        order.ShouldBe(["page-1.png", "page-2.png", "page-10.png"]);
    }

    private sealed class OrderingRunner(List<string> seen) : IProcessRunner
    {
        public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, int maxOutputChars)
        {
            if (fileName == "pdftoppm")
            {
                var prefix = arguments[^1];
                foreach (var n in new[] { 2, 10, 1 }) File.WriteAllBytes($"{prefix}-{n}.png", [1]);
                return new ProcessResult(0, "", false, false);
            }
            seen.Add(Path.GetFileName(arguments[0]));
            return new ProcessResult(0, "x", false, false);
        }
    }

    [Fact]
    public void The_commands_get_their_arguments_as_a_list_with_the_page_limit_and_language()
    {
        var runner = new FakeRunner { Pages = 1 };
        Ocr(runner, o => { o.MaxPages = 4; o.Language = "eng+fra"; }).Extract(SomePdf);

        var render = runner.Calls[0];
        render.File.ShouldBe("pdftoppm");
        render.Args.Take(4).ShouldBe(["-f", "1", "-l", "4"]);
        render.Args.ShouldContain("-png");
        render.Args.ShouldContain("-scale-to-x");
        render.Args.Single(a => a.EndsWith("in.pdf")).ShouldNotBeNull();

        var read = runner.Calls[1];
        read.File.ShouldBe("tesseract");
        read.Args[1].ShouldBe("stdout");
        read.Args.Skip(2).ShouldBe(["-l", "eng+fra"]);
        read.MaxOutput.ShouldBe(PdfOcr.MaxTextChars);
        runner.InputExistedWhenRendering.ShouldBeTrue();
    }

    [Fact]
    public void No_more_than_the_page_limit_is_read_even_if_the_renderer_makes_more_images()
    {
        var runner = new FakeRunner { Pages = 9 };
        Ocr(runner).Extract(SomePdf).Split('\n').Length.ShouldBe(5);
        runner.Calls.Count(c => c.File == "tesseract").ShouldBe(5);
    }

    [Fact]
    public void The_temporary_folder_is_deleted_after_success_and_after_failure()
    {
        var ok = new FakeRunner();
        Ocr(ok).Extract(SomePdf);
        Directory.Exists(ok.Folder).ShouldBeFalse();

        var failed = new FakeRunner { Read = _ => new ProcessResult(1, "", false, false) };
        Ocr(failed).Extract(SomePdf).ShouldBe("");
        Directory.Exists(failed.Folder).ShouldBeFalse();
    }

    [Fact]
    public void Each_command_gets_what_is_left_of_one_budget_for_the_whole_file()
    {
        var runner = new FakeRunner { Pages = 2 };
        Ocr(runner, o => o.TimeoutSeconds = 30).Extract(SomePdf);
        runner.Calls.ShouldAllBe(c => c.Timeout <= TimeSpan.FromSeconds(30) && c.Timeout > TimeSpan.Zero);
        runner.Calls.Select(c => c.Timeout).ShouldBe(runner.Calls.Select(c => c.Timeout).OrderDescending());   // never more than the one before
    }

    [Fact]
    public void A_renderer_that_times_out_gives_no_text_and_reads_no_pages()
    {
        var runner = new FakeRunner { Render = _ => new ProcessResult(-1, "", TimedOut: true, NotFound: false) };
        Ocr(runner).Extract(SomePdf).ShouldBe("");
        runner.Calls.ShouldAllBe(c => c.File == "pdftoppm");
        Directory.Exists(runner.Folder).ShouldBeFalse();
    }

    [Fact]
    public void A_page_that_times_out_stops_the_job_and_keeps_what_was_read()
    {
        var runner = new FakeRunner { Pages = 3, Read = n => n == 2 ? new ProcessResult(-1, "", true, false) : new ProcessResult(0, $"page {n}", false, false) };
        Ocr(runner).Extract(SomePdf).ShouldBe("page 1");
        runner.Calls.Count(c => c.File == "tesseract").ShouldBe(2);
    }

    [Fact]
    public void A_missing_tool_gives_no_text_and_is_reported_once()
    {
        var runner = new FakeRunner { Render = _ => new ProcessResult(-1, "", false, NotFound: true) };
        var log = new CapturingLogger<PdfOcr>();
        var ocr = Ocr(runner, log: log);
        ocr.Extract(SomePdf).ShouldBe("");
        ocr.Extract(SomePdf).ShouldBe("");
        log.Warnings.Count.ShouldBe(1);
        log.Warnings[0].ShouldContain("not installed");
    }

    [Fact]
    public void One_message_can_have_only_so_many_scanned_files_read()
    {
        var runner = new FakeRunner { Pages = 1 };
        var perMessage = Ocr(runner, o => o.MaxFilesPerMessage = 2).ForMessage();
        perMessage.Extract(SomePdf).ShouldNotBeEmpty();
        perMessage.Extract(SomePdf).ShouldNotBeEmpty();
        perMessage.Extract(SomePdf).ShouldBe("");                                   // the third file in the same message
        runner.Calls.Count(c => c.File == "pdftoppm").ShouldBe(2);

        var nextMessage = Ocr(runner, o => o.MaxFilesPerMessage = 2).ForMessage();   // a fresh budget
        nextMessage.Extract(SomePdf).ShouldNotBeEmpty();
        runner.Calls.Count(c => c.File == "pdftoppm").ShouldBe(3);
    }

    [Fact]
    public void Switched_off_it_starts_nothing()
    {
        var runner = new FakeRunner();
        Ocr(runner, o => o.Enabled = false).Extract(SomePdf).ShouldBe("");
        runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void An_empty_file_starts_nothing()
    {
        var runner = new FakeRunner();
        Ocr(runner).Extract([]).ShouldBe("");
        runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void Recognised_text_is_capped()
    {
        var runner = new FakeRunner { Pages = 5, Read = _ => new ProcessResult(0, new string('x', 120_000), false, false) };
        Ocr(runner).Extract(SomePdf).Length.ShouldBeLessThanOrEqualTo(PdfOcr.MaxTextChars);
    }

    [Fact]
    public void The_logs_name_tools_and_codes_never_the_recognised_text()
    {
        var runner = new FakeRunner { Read = _ => new ProcessResult(2, "SECRET AMOUNT 999.99", false, false) };
        var log = new CapturingLogger<PdfOcr>();
        Ocr(runner, log: log).Extract(SomePdf);
        log.Warnings.ShouldNotBeEmpty();
        log.Warnings.ShouldAllBe(w => !w.Contains("SECRET") && !w.Contains("999"));
    }
}

public class PdfTextWithOcrTests
{
    private sealed class FakeOcr(string text) : IPdfOcr
    {
        public int Calls { get; private set; }
        public Exception? Throws { get; init; }
        public string Extract(byte[] pdf) { Calls++; if (Throws is not null) throw Throws; return text; }
    }

    private static byte[] MakePdf(string text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(595, 842).AddText(text, 12, new PdfPoint(40, 780), font);
        return builder.Build();
    }

    [Fact]
    public void A_pdf_with_a_text_layer_is_not_sent_to_ocr()
    {
        var ocr = new FakeOcr("scanned");
        PdfText.Extract(MakePdf("Amount due 123.45 by 15 January 2027"), ocr).ShouldContain("Amount due 123.45");
        ocr.Calls.ShouldBe(0);
    }

    [Fact]
    public void A_pdf_with_no_text_layer_is_read_by_ocr()
    {
        var ocr = new FakeOcr("Amount due 123.45 by 15 January 2027");
        PdfText.Extract(MakePdf(""), ocr).ShouldBe("Amount due 123.45 by 15 January 2027");
        ocr.Calls.ShouldBe(1);
    }

    [Fact]
    public void A_stray_page_number_does_not_count_as_a_text_layer()
    {
        var ocr = new FakeOcr("Amount due 123.45 by 15 January 2027");
        PdfText.Extract(MakePdf("1"), ocr).ShouldBe("Amount due 123.45 by 15 January 2027");
    }

    [Fact]
    public void Without_an_ocr_reader_a_scanned_pdf_still_gives_empty_text() => PdfText.Extract(MakePdf("")).ShouldBe("");

    [Fact]
    public void A_failing_ocr_reader_never_fails_the_message()
    {
        var ocr = new FakeOcr("") { Throws = new InvalidOperationException("boom") };
        PdfText.Extract(MakePdf(""), ocr).ShouldBe("");
    }

    [Fact]
    public void A_file_that_cannot_be_opened_is_not_a_scan_and_starts_no_ocr()
    {
        var ocr = new FakeOcr("anything");
        PdfText.Extract("not a pdf"u8.ToArray(), ocr).ShouldBe("");
        ocr.Calls.ShouldBe(0);
    }
}

public class ProcessRunnerTests
{
    private readonly ProcessRunner _runner = new();

    [Fact]
    public void A_program_that_is_not_installed_is_reported_not_thrown()
    {
        var r = _runner.Run("definitely-not-a-real-program-xyz", [], TimeSpan.FromSeconds(5), 100);
        (r.NotFound, r.Ok).ShouldBe((true, false));
    }

    [Fact]
    public void Output_is_returned_and_capped()
    {
        var r = _runner.Run("dotnet", ["--version"], TimeSpan.FromSeconds(60), 3);
        r.Ok.ShouldBeTrue();
        r.StdOut.Length.ShouldBe(3);
        _runner.Run("dotnet", ["--version"], TimeSpan.FromSeconds(60), 1000).StdOut.Trim().ShouldMatch(@"^\d+\.\d+\.\d+");
    }

    [Fact]
    public void A_program_that_runs_too_long_is_killed()
    {
        var (file, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 20" })
            : ("sleep", ["20"]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = _runner.Run(file, args, TimeSpan.FromMilliseconds(1500), 100);
        r.TimedOut.ShouldBeTrue();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void Arguments_are_not_run_through_a_shell()
    {
        // If a shell were involved, the semicolon would start a second command that prints "injected" on a line of its own.
        // dotnet only rejects the odd argument (and may quote it back inside a longer line).
        var r = _runner.Run("dotnet", ["--version; echo injected"], TimeSpan.FromSeconds(60), 5000);
        r.StdOut.Split('\n').Select(l => l.Trim()).ShouldNotContain("injected");
    }
}

public class LogSetupTests
{
    private static IConfiguration Config(params (string, string)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

    private static string[] Lines(StringWriter w) => w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Json_is_the_default_one_object_per_line_with_the_rendered_message()
    {
        var output = new StringWriter();
        using (var log = LogSetup.Create(Config(), output))
        {
            log.Information("Message {Account}/{Id}: {Outcome} ({Items} items)", "acct", "ab12cd34", "Shadow", 1);
            log.Warning("Second line");
        }
        var lines = Lines(output);
        lines.Length.ShouldBe(2);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        first.GetProperty("@m").GetString().ShouldBe("Message \"acct\"/\"ab12cd34\": \"Shadow\" (1 items)");
        first.GetProperty("Id").GetString().ShouldBe("ab12cd34");
        first.GetProperty("App").GetString().ShouldBe("mail-reminder");
        JsonDocument.Parse(lines[1]).RootElement.GetProperty("@l").GetString().ShouldBe("Warning");
    }

    [Fact]
    public void Text_format_is_available_for_a_terminal()
    {
        var output = new StringWriter();
        using (var log = LogSetup.Create(Config(("Logging:Format", "text")), output)) log.Warning("Hello {Name}", "world");
        output.ToString().ShouldMatch(@"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d WRN\] Hello world\r?\n$");
    }

    [Fact]
    public void Levels_follow_the_logging_section_with_per_category_overrides()
    {
        var output = new StringWriter();
        using (var log = LogSetup.Create(Config(("Logging:LogLevel:Default", "Warning"), ("Logging:LogLevel:MailReminder.Core", "Information")), output))
        {
            log.Information("dropped");
            log.ForContext("SourceContext", "MailReminder.Core.CycleRunner").Information("kept");
            log.ForContext("SourceContext", "Other.Thing").Information("also dropped");
            log.Warning("kept too");
        }
        Lines(output).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("@m").GetString()).ShouldBe(["kept", "kept too"]);
    }

    [Theory]
    [InlineData("Trace", LogEventLevel.Verbose)]
    [InlineData("debug", LogEventLevel.Debug)]
    [InlineData("Information", LogEventLevel.Information)]
    [InlineData("Warning", LogEventLevel.Warning)]
    [InlineData("Error", LogEventLevel.Error)]
    [InlineData("Critical", LogEventLevel.Fatal)]
    [InlineData("nonsense", LogEventLevel.Information)]
    [InlineData(null, LogEventLevel.Information)]
    public void Level_names_map_onto_serilog(string? name, LogEventLevel expected) =>
        LogSetup.ParseLevel(name, LogEventLevel.Information).ShouldBe(expected);

    [Fact]
    public void Level_none_logs_nothing()
    {
        var output = new StringWriter();
        using (var log = LogSetup.Create(Config(("Logging:LogLevel:Default", "None")), output)) log.Fatal("nothing");
        output.ToString().ShouldBeEmpty();
    }
}

public class LogHygieneTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MailReminder.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void No_log_call_names_email_content_or_an_address()
    {
        // Message ids go through Ids.Short, and logs carry counts and exception type names. A log statement that mentions any of
        // these members would put email content, a sender or a raw attachment name in the log.
        var forbidden = new[] { ".Subject", ".BodyText", ".FromAddress", ".FromName", ".Attachments", ".SourceDateText", ".InviteEvidence", "Excerpt" };
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                                 && !f.Contains($"{Path.DirectorySeparatorChar}MailReminder.Cli{Path.DirectorySeparatorChar}")))   // the CLI prints for a person on purpose
        {
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\b_?log\.Log\w+\((?:[^;]|\n)*?\);"))
                foreach (var f in forbidden)
                    if (m.Value.Contains(f)) offenders.Add($"{Path.GetFileName(file)}: {m.Value.Split('\n')[0].Trim()} (mentions {f})");
        }
        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void The_image_installs_the_ocr_tools_and_still_runs_as_a_non_root_user()
    {
        var docker = File.ReadAllText(Path.Combine(Root(), "deploy", "Dockerfile"));
        docker.ShouldContain("tesseract-ocr");
        docker.ShouldContain("tesseract-ocr-eng");
        docker.ShouldContain("poppler-utils");
        docker.ShouldContain("USER 568:568");
        docker.IndexOf("apt-get install", StringComparison.Ordinal).ShouldBeLessThan(docker.IndexOf("USER 568:568", StringComparison.Ordinal));
    }
}

public class DigestStatsStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private async Task<SqliteStateStore> Store()
    {
        var s = new SqliteStateStore(_dir.File("data/state.db"), _clock);
        await s.MigrateAsync(default);
        return s;
    }

    private static MessageCommit Message(string id, MessageOutcome outcome, int attempts = 0, ReminderStatus? reminder = null, string? key = null) =>
        new(new ProcessedMessage("acct", id, outcome, attempts, null), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            reminder is null ? [] : [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{}", "x", ValidationStatus.Accepted, []), new ReminderCommit(key ?? id, reminder.Value, []))]);

    [Fact]
    public async Task Counts_messages_by_outcome_within_the_window_only()
    {
        var s = await Store();
        _clock.Now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);          // older than the window
        await s.CommitMessageAsync(Message("old", MessageOutcome.Shadow), default);
        _clock.Now = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);
        await s.CommitMessageAsync(Message("a", MessageOutcome.Shadow), default);
        await s.CommitMessageAsync(Message("b", MessageOutcome.Shadow), default);
        await s.CommitMessageAsync(Message("c", MessageOutcome.SkippedFilter), default);

        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var stats = await s.GetDigestStatsAsync(now.AddHours(-24), now.AddDays(-14), default);
        stats.Outcomes.ShouldBe(new Dictionary<MessageOutcome, int> { [MessageOutcome.Shadow] = 2, [MessageOutcome.SkippedFilter] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task Counts_review_items_in_their_window_and_parked_messages()
    {
        var s = await Store();
        _clock.Now = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);   // too old to count as waiting
        await s.CommitMessageAsync(Message("r-old", MessageOutcome.Review, reminder: ReminderStatus.Review), default);
        _clock.Now = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        await s.CommitMessageAsync(Message("r1", MessageOutcome.Review, reminder: ReminderStatus.Review), default);
        await s.CommitMessageAsync(Message("s1", MessageOutcome.Shadow, reminder: ReminderStatus.Shadow), default);
        _clock.Now = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);
        await s.CommitMessageAsync(Message("e1", MessageOutcome.Error, attempts: 1), default);    // will retry: not parked
        await s.CommitMessageAsync(Message("e3", MessageOutcome.Error, attempts: 3), default);    // parked

        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var stats = await s.GetDigestStatsAsync(now.AddHours(-24), now.AddDays(-14), default);
        (stats.ReviewWaiting, stats.Parked).ShouldBe((1, 1));
        stats.Outcomes[MessageOutcome.Error].ShouldBe(2);
    }

    [Fact]
    public async Task An_empty_database_gives_zeros()
    {
        var s = await Store();
        var stats = await s.GetDigestStatsAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, default);
        (stats.Outcomes.Count, stats.ReviewWaiting, stats.Parked).ShouldBe((0, 0, 0));
    }
}
