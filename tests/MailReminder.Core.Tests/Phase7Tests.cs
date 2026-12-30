using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static MailReminder.Core.Tests.Harness;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class DailyDigestTests
{
    // Australia/Sydney is UTC+11 in December. NowUtc is 11:00 local on 10/12/2026.
    private static readonly DateTimeOffset SevenLocal = new(2026, 12, 9, 20, 0, 0, TimeSpan.Zero);          // 07:00 on 10/12
    private static readonly DateTimeOffset SevenThirtyOne = new(2026, 12, 9, 20, 31, 0, TimeSpan.Zero);     // 07:31 on 10/12

    private static Harness With(params (string, string?)[] config) => new(null, [new FakeSource("work"), new FakeSource("gmail-1")], config);
    private static DailyDigest Digest(Harness h) => h.Services.GetRequiredService<DailyDigest>();

    [Fact]
    public async Task Nothing_is_sent_before_the_digest_time()
    {
        using var h = With();
        h.Clock.Now = SevenLocal;
        (await Digest(h).MaybeSendAsync(default)).ShouldBeFalse();
        h.Alerts.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task One_digest_is_sent_on_the_first_check_after_the_time_and_not_again_that_day()
    {
        using var h = With();
        h.Clock.Now = SevenThirtyOne;
        (await Digest(h).MaybeSendAsync(default)).ShouldBeTrue();
        h.Clock.Now = SevenThirtyOne.AddHours(5);
        (await Digest(h).MaybeSendAsync(default)).ShouldBeFalse();
        h.Alerts.Sent.Count.ShouldBe(1);
        h.Alerts.Sent[0].Title.ShouldBe("Mail reminder digest 10/12/2026");   // dd/MM/yyyy, local date
    }

    [Fact]
    public async Task The_next_day_gets_its_own_digest()
    {
        using var h = With();
        h.Clock.Now = SevenThirtyOne;
        await Digest(h).MaybeSendAsync(default);
        h.Clock.Now = SevenThirtyOne.AddDays(1);
        (await Digest(h).MaybeSendAsync(default)).ShouldBeTrue();
        h.Alerts.Sent.Select(s => s.Title).ShouldBe(["Mail reminder digest 10/12/2026", "Mail reminder digest 11/12/2026"]);
    }

    [Fact]
    public async Task A_restart_the_same_day_does_not_send_a_second_digest()
    {
        using var h = With();
        h.Clock.Now = SevenThirtyOne;
        await Digest(h).MaybeSendAsync(default);

        // A new process, the same database: the marker is in the store.
        using var restarted = With();
        restarted.Store.Checkpoints[DailyDigest.MarkerKey] = h.Store.Checkpoints[DailyDigest.MarkerKey];
        restarted.Clock.Now = SevenThirtyOne.AddHours(2);
        (await Digest(restarted).MaybeSendAsync(default)).ShouldBeFalse();
        restarted.Alerts.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_send_is_retried_on_the_next_check_and_does_not_count_as_sent()
    {
        using var h = With();
        h.Clock.Now = SevenThirtyOne;
        h.Alerts.Fail = new HttpRequestException("ntfy is down");
        (await Digest(h).MaybeSendAsync(default)).ShouldBeFalse();
        h.Store.Checkpoints.ContainsKey(DailyDigest.MarkerKey).ShouldBeFalse();

        h.Alerts.Fail = null;
        (await Digest(h).MaybeSendAsync(default)).ShouldBeTrue();
    }

    [Fact]
    public async Task It_can_be_switched_off_and_moved_to_another_time()
    {
        using var off = With(("Alerts:DigestEnabled", "false"));
        off.Clock.Now = SevenThirtyOne;
        (await Digest(off).MaybeSendAsync(default)).ShouldBeFalse();

        using var late = With(("Alerts:DigestTime", "18:00"));
        late.Clock.Now = SevenThirtyOne;
        (await Digest(late).MaybeSendAsync(default)).ShouldBeFalse();
        late.Clock.Now = new DateTimeOffset(2026, 12, 10, 7, 1, 0, TimeSpan.Zero);   // 18:01 local
        (await Digest(late).MaybeSendAsync(default)).ShouldBeTrue();
    }

    [Fact]
    public async Task The_message_has_counts_by_outcome_review_items_and_the_mode_and_nothing_else()
    {
        using var h = With();
        h.Store.Stats = new DigestStats(new Dictionary<MessageOutcome, int>
            { [MessageOutcome.Shadow] = 2, [MessageOutcome.SkippedFilter] = 9, [MessageOutcome.Review] = 1 }, ReviewWaiting: 3, Parked: 0);
        h.Clock.Now = SevenThirtyOne;
        h.Runner.GetType();   // the runner is not needed: the digest only reads the store
        // Both accounts count as polled just now, so none is stale.
        var polls = h.Services.GetRequiredService<PollTracker>();
        polls.RecordSuccess("work"); polls.RecordSuccess("gmail-1");

        await Digest(h).MaybeSendAsync(default);
        var (_, message, priority) = h.Alerts.Sent.Single();
        priority.ShouldBe(AlertPriority.Default);
        message.ShouldBe(string.Join("\n",
            "Last 24 hours: 12 messages",
            "  SkippedFilter 9, Review 1, Shadow 2",
            "Waiting for review: 3 (last 14 days)",
            "Accounts: all polled within the last 1 hour",
            "Mode: shadow, no calendar writes"));
    }

    [Fact]
    public async Task An_account_not_polled_for_over_an_hour_is_flagged_and_the_digest_goes_out_at_high_priority()
    {
        using var h = With();
        var polls = h.Services.GetRequiredService<PollTracker>();   // created now: "since start" is the start time
        h.Clock.Now = h.Clock.Now.AddHours(30);
        polls.RecordSuccess("gmail-1");   // work never succeeded since the start; gmail-1 just did
        h.Clock.Now = h.Clock.Now.AddMinutes(61);
        polls.RecordSuccess("gmail-1");
        h.Clock.Now = h.Clock.Now.AddMinutes(90);

        await Digest(h).MaybeSendAsync(default);
        var (_, message, priority) = h.Alerts.Sent.Single();
        priority.ShouldBe(AlertPriority.High);
        message.ShouldContain("ACCOUNTS NEEDING ATTENTION (no successful poll for over 1 hour, or failing now)");
        message.ShouldContain("work: no successful poll since the app started 32 hours ago");
        message.ShouldContain("gmail-1: last success 1 hour ago");
    }

    [Fact]
    public async Task Parked_messages_and_live_mode_are_reported()
    {
        using var h = With(("Worker:DryRun", "false"));
        h.Store.Stats = new DigestStats(new Dictionary<MessageOutcome, int> { [MessageOutcome.Error] = 1, [MessageOutcome.Written] = 1 }, 0, Parked: 1);
        h.Clock.Now = SevenThirtyOne;
        var polls = h.Services.GetRequiredService<PollTracker>();
        polls.RecordSuccess("work"); polls.RecordSuccess("gmail-1");
        await Digest(h).MaybeSendAsync(default);
        var message = h.Alerts.Sent.Single().Message;
        message.ShouldContain("Parked after repeated failures: 1");
        message.ShouldContain("Mode: live");
        message.ShouldContain("Last 24 hours: 2 messages");
    }

    [Fact]
    public async Task A_cycle_records_a_successful_poll_for_each_account_that_finished_and_not_for_one_that_failed()
    {
        var failing = new FakeSource("gmail-1") { Fail = () => new InvalidOperationException("boom") };
        using var h = new Harness(null, [new FakeSource("work", Msg("m1", account: "work")), failing]);
        await h.Runner.RunOnceAsync(default);
        h.Clock.Now = h.Clock.Now.AddHours(2);
        await h.Runner.RunOnceAsync(default);   // work succeeds again, gmail-1 fails again
        h.Clock.Now = h.Clock.Now.AddMinutes(30);

        var polls = h.Services.GetRequiredService<PollTracker>();
        polls.Stale(["work", "gmail-1"], TimeSpan.FromHours(1)).Select(s => s.AccountId).ShouldBe(["gmail-1"]);   // never succeeded, 2.5 hours since the start
        polls.Stale(["work", "gmail-1"], TimeSpan.FromHours(3)).Select(s => s.AccountId).ShouldBe(["gmail-1"]);   // still flagged: its latest poll failed
    }

    [Fact]
    public async Task An_account_whose_latest_poll_failed_is_flagged_even_though_its_last_success_is_recent()
    {
        var failing = new FakeSource("gmail-1") { Fail = () => new InvalidOperationException("boom") };
        using var h = new Harness(null, [new FakeSource("work"), failing]);
        var polls = h.Services.GetRequiredService<PollTracker>();
        polls.RecordSuccess("gmail-1");                       // it worked 10 minutes ago ...
        h.Clock.Now = h.Clock.Now.AddMinutes(10);
        await h.Runner.RunOnceAsync(default);                 // ... and failed just now; work succeeded

        var stale = polls.Stale(["work", "gmail-1"], TimeSpan.FromHours(1));
        stale.Select(s => (s.AccountId, s.Failing)).ShouldBe([("gmail-1", true)]);

        h.Clock.Now = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);   // 12:00 local: past the digest time
        await h.Services.GetRequiredService<DailyDigest>().MaybeSendAsync(default);
        var (_, message, priority) = h.Alerts.Sent.Single();
        priority.ShouldBe(AlertPriority.High);
        message.ShouldContain("gmail-1: last success");
        message.ShouldContain("failing now");

        // A later success clears it.
        polls.RecordSuccess("gmail-1");
        polls.Stale(["gmail-1"], TimeSpan.FromHours(1)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_digest_ntfy_refused_is_not_marked_as_sent_and_is_tried_again()
    {
        using var h = With();
        h.Clock.Now = SevenThirtyOne;
        h.Alerts.Fail = new HttpRequestException("ntfy returned HTTP 401");
        (await Digest(h).MaybeSendAsync(default)).ShouldBeFalse();
        h.Store.Checkpoints.ShouldNotContainKey(DailyDigest.MarkerKey);
        h.Alerts.Fail = null;
        (await Digest(h).MaybeSendAsync(default)).ShouldBeTrue();
    }

    [Fact]
    public void The_text_is_made_of_counts_and_configured_account_names_only()
    {
        var text = DailyDigest.Compose(new DigestStats(new Dictionary<MessageOutcome, int> { [MessageOutcome.Shadow] = 1 }, 0, 0),
            [new StaleAccount("work", TimeSpan.FromHours(5), false)], new AlertsOptions(), dryRun: true);
        text.ShouldNotContain("@");
        text.ShouldNotContain("http");
    }

    private static string Digest(int held, int forced) =>
        DailyDigest.Compose(new DigestStats(new Dictionary<MessageOutcome, int>(), 0, 0), [], new AlertsOptions(), dryRun: true, ollama: (held, forced));

    [Fact]
    public void The_digest_says_when_ollama_was_busy_and_stays_silent_when_it_was_not()
    {
        Digest(0, 0).ShouldNotContain("Ollama");
        Digest(3, 1).ShouldContain("Ollama was busy with another model: 3 cycles held back, our model loaded anyway 1 time (counted since the app started)");
        Digest(1, 0).ShouldContain("1 cycle held back, our model loaded anyway 0 times");
    }
}

public class Phase7OptionsTests
{
    private static T Options<T>(string section, params (string, string?)[] c) where T : class =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
            .BuildServiceProvider(new ServiceCollection().AddMailReminderCore(Config(c)).AddSingleton<TimeProvider>(TimeProvider.System))
            .GetRequiredService<IOptions<T>>().Value;

    [Fact]
    public void Defaults_are_ocr_on_30_seconds_5_pages_and_a_digest_at_0730()
    {
        var ocr = Options<OcrOptions>("Ocr");
        (ocr.Enabled, ocr.TimeoutSeconds, ocr.MaxPages, ocr.Language, ocr.MaxFilesPerMessage).ShouldBe((true, 30, 5, "eng", 3));
        var alerts = Options<AlertsOptions>("Alerts");
        (alerts.DigestEnabled, alerts.DigestTime, alerts.StaleAfterMinutes, alerts.ReviewWindowDays).ShouldBe((true, "07:30", 60, 14));
    }

    [Theory]
    [InlineData("Alerts:DigestTime", "7.30am")]
    [InlineData("Alerts:DigestTime", "25:00")]
    [InlineData("Alerts:StaleAfterMinutes", "0")]
    [InlineData("Alerts:ReviewWindowDays", "0")]
    [InlineData("Ocr:TimeoutSeconds", "0")]
    [InlineData("Ocr:TimeoutSeconds", "301")]
    [InlineData("Ocr:MaxPages", "0")]
    [InlineData("Ocr:MaxPages", "21")]
    [InlineData("Ocr:MaxFilesPerMessage", "0")]
    [InlineData("Ocr:MaxFilesPerMessage", "21")]
    [InlineData("Ocr:Language", "eng\n")]
    [InlineData("Ocr:Language", "eng; rm -rf /")]
    [InlineData("Ocr:Language", "")]
    [InlineData("Ocr:TesseractPath", "")]
    [InlineData("Ocr:PdfToPpmPath", " ")]
    public void A_bad_setting_stops_the_app_at_start(string key, string value)
    {
        var section = key.Split(':')[0];
        Should.Throw<OptionsValidationException>(() =>
        {
            if (section == "Ocr") Options<OcrOptions>(section, (key, value));
            else Options<AlertsOptions>(section, (key, value));
        });
    }

    [Theory]
    [InlineData("eng")]
    [InlineData("eng+fra")]
    [InlineData("chi_sim")]
    public void Language_packs_are_accepted(string language) =>
        Options<OcrOptions>("Ocr", ("Ocr:Language", language)).Language.ShouldBe(language);
}
