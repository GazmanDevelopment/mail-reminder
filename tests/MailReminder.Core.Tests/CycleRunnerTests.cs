using Microsoft.Extensions.DependencyInjection;
using static MailReminder.Core.Tests.Harness;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class CycleRunnerTests
{
    private static Harness With(FakeSource source, Func<ExtractionInput, ExtractionResult>? extractor = null, params (string, string?)[] config) =>
        new(extractor, [source], config);

    [Fact]
    public async Task Processes_new_messages_records_shadow_rows_commits_the_checkpoint_and_writes_the_heartbeat()
    {
        var source = new FakeSource("acct", Msg("m1"), Msg("m2", body: "Hello", subject: "Hi", from: "friend@unknown.example"));
        using var h = With(source);
        var summary = await h.Runner.RunOnceAsync(default);

        summary.Processed.ShouldBe(2);
        summary.ByOutcome[MessageOutcome.Shadow].ShouldBe(1);
        summary.ByOutcome[MessageOutcome.SkippedFilter].ShouldBe(1);
        h.Store.Messages.Count.ShouldBe(2);
        h.Store.ReminderRows.ShouldBe(1);
        source.Commits.ShouldBe(1);
        File.Exists(h.HeartbeatPath).ShouldBeTrue();
        h.Store.Purges.ShouldBe(1);
    }

    [Fact]
    public async Task Every_saved_message_carries_its_sender_and_subject_for_the_web_page()
    {
        using var h = With(new FakeSource("acct", Msg("m1", subject: "Your bill", from: "billing@energy.example")));
        await h.Runner.RunOnceAsync(default);

        var commit = h.Store.Commits.Single();
        (commit.SenderDomain, commit.Subject).ShouldBe(("energy.example", "Your bill"));
        commit.SenderDisplay.ShouldNotBeNull().ShouldContain("<billing@energy.example>");
    }

    [Fact]
    public async Task Writes_to_the_calendar_only_when_dry_run_is_configured_off()
    {
        using var shadow = With(new FakeSource("acct", Msg("m1")));
        await shadow.Runner.RunOnceAsync(default);
        shadow.Sink.Calls.ShouldBeEmpty();   // DryRun defaults to true: no calendar is ever touched

        using var live = With(new FakeSource("acct", Msg("m1")), config: [("Worker:DryRun", "false")]);
        var summary = await live.Runner.RunOnceAsync(default);
        summary.ByOutcome[MessageOutcome.Written].ShouldBe(1);
        live.Sink.Created.Count.ShouldBe(1);
        var reminder = live.Store.Commits.Single().Items.Single().Reminder!;
        (reminder.Status, reminder.GraphEventId).ShouldBe((ReminderStatus.Created, "event-1"));
    }

    [Fact]
    public async Task Skips_messages_that_already_have_a_final_outcome()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source);
        h.Store.Messages[("acct", "m1")] = new ProcessedMessage("acct", "m1", MessageOutcome.Shadow, 0, null);
        var summary = await h.Runner.RunOnceAsync(default);
        summary.Processed.ShouldBe(0);
        h.Extractor.Calls.ShouldBe(0);
        source.Commits.ShouldBe(1);   // nothing outstanding, so the checkpoint can move
    }

    [Fact]
    public async Task Running_the_same_batch_twice_creates_no_duplicates()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source);
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        (h.Store.Commits.Count, h.Store.ReminderRows, h.Extractor.Calls).ShouldBe((1, 1, 1));
    }

    [Fact]
    public async Task Two_messages_about_the_same_bill_make_one_reminder()
    {
        using var h = With(new FakeSource("acct", Msg("m1"), Msg("m2")));
        await h.Runner.RunOnceAsync(default);
        h.Store.ReminderRows.ShouldBe(1);
        h.Store.Commits.Count.ShouldBe(2);
    }

    // ---------------- errors and retries ----------------

    [Fact]
    public async Task A_failing_message_holds_the_checkpoint_back_until_it_has_used_its_attempts_then_is_parked_with_an_alert()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source, _ => throw new ExtractionFailedException("bad json"));

        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Attempts.ShouldBe(1);
        source.Commits.ShouldBe(0);

        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Attempts.ShouldBe(2);
        source.Commits.ShouldBe(0);
        h.Alerts.Sent.ShouldBeEmpty();

        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Attempts.ShouldBe(3);
        source.Commits.ShouldBe(1);                       // parked: now final, so the checkpoint moves on
        h.Alerts.Sent.Single().Title.ShouldBe("Message parked");

        await h.Runner.RunOnceAsync(default);             // a parked message is never retried again
        h.Extractor.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task A_cycle_held_back_for_another_model_leaves_the_mail_pending_and_is_not_an_outage()
    {
        var first = new FakeSource("a", Msg("m1", account: "a"));
        var second = new FakeSource("b", Msg("m2", account: "b"));
        var h = new Harness(null, [first, second]);
        using var _ = h;
        h.Host.YieldFails = new ModelHeldBackException("Ollama has other:1b loaded, so this cycle waits");

        var summary = await h.Runner.RunOnceAsync(default);

        summary.HeldBack.ShouldBeTrue();
        summary.Aborted.ShouldBeFalse();          // a choice, not an outage
        h.Store.Messages.ShouldBeEmpty();          // nothing recorded: the mail is simply still pending
        h.Host.Warms.ShouldBe(0);                  // and the model was never loaded
        (first.Commits, second.Commits).ShouldBe((0, 0));
        h.Host.Yields.ShouldBe(1);                 // Ollama was asked once for the whole cycle, so two accounts do not use up the cap twice
        File.Exists(h.HeartbeatPath).ShouldBeTrue();
    }

    [Fact]
    public async Task A_hold_does_not_stop_other_accounts_whose_mail_needs_no_model()
    {
        var needsModel = new FakeSource("a", Msg("m1", account: "a"));
        var invite = new FakeSource("b", Msg("m2", account: "b", calendar: true));   // a native invite: skipped without the model
        var h = new Harness(null, [needsModel, invite]);
        using var _ = h;
        h.Host.YieldFails = new ModelHeldBackException("waiting");

        var summary = await h.Runner.RunOnceAsync(default);

        summary.HeldBack.ShouldBeTrue();
        invite.Enumerations.ShouldBe(1);
        invite.Commits.ShouldBe(1);                // its checkpoint moved
        h.Store.Messages.Select(m => m.Value.MessageId).ShouldBe(["m2"]);
        needsModel.Commits.ShouldBe(0);            // and the one that needs the model stays pending
    }

    [Fact]
    public async Task A_held_account_still_counts_as_polled_so_it_is_not_reported_as_stale()
    {
        var h = new Harness(null, [new FakeSource("acct", Msg("m1"))]);
        using var _ = h;
        h.Host.YieldFails = new ModelHeldBackException("waiting");
        var polls = h.Services.GetRequiredService<PollTracker>();

        h.Clock.Now = h.Clock.Now.AddMinutes(90);   // longer than the stale limit since the app started
        await h.Runner.RunOnceAsync(default);       // held back, but the poll itself worked

        polls.Stale(["acct"], TimeSpan.FromMinutes(60)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Cycles_held_back_never_raise_the_outage_alert_and_the_next_free_cycle_processes_the_mail()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source);
        h.Host.YieldFails = new ModelHeldBackException("waiting");
        for (var i = 0; i < 10; i++) (await h.Runner.RunOnceAsync(default)).HeldBack.ShouldBeTrue();
        h.Alerts.Sent.ShouldBeEmpty();             // ten in a row, and still no "Ollama unavailable"

        h.Host.YieldFails = null;                  // the other model has gone
        (await h.Runner.RunOnceAsync(default)).Processed.ShouldBe(1);
        h.Host.Warms.ShouldBe(1);
    }

    [Fact]
    public async Task An_unavailable_extractor_records_nothing_and_stops_the_cycle()
    {
        var first = new FakeSource("a", Msg("m1", account: "a"));
        var second = new FakeSource("b", Msg("m2", account: "b"));
        var h = new Harness(_ => throw new ExtractorUnavailableException("down"), [first, second]);
        using var _ = h;

        var summary = await h.Runner.RunOnceAsync(default);
        summary.Aborted.ShouldBeTrue();
        h.Store.Messages.ShouldBeEmpty();
        (first.Commits, second.Commits, second.Enumerations).ShouldBe((0, 0, 0));
        File.Exists(h.HeartbeatPath).ShouldBeTrue();      // the process is alive, so the healthcheck stays green
    }

    [Fact]
    public async Task Messages_stay_pending_while_the_extractor_is_down_and_are_picked_up_when_it_returns()
    {
        var down = true;
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source, i => down ? throw new ExtractorUnavailableException("down") : Result(Bill()));

        await h.Runner.RunOnceAsync(default);
        h.Store.Messages.ShouldBeEmpty();

        down = false;
        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Outcome.ShouldBe(MessageOutcome.Shadow);
        source.Commits.ShouldBe(1);
    }

    [Fact]
    public async Task A_warm_up_failure_stops_the_cycle_like_any_outage()
    {
        using var h = With(new FakeSource("acct", Msg("m1")));
        h.Host.WarmFails = new ExtractorUnavailableException("load timeout");
        (await h.Runner.RunOnceAsync(default)).Aborted.ShouldBeTrue();
        h.Store.Messages.ShouldBeEmpty();
    }

    // ---------------- sign-in problems ----------------

    [Fact]
    public async Task A_revoked_sign_in_alerts_once_and_the_other_accounts_still_run()
    {
        var broken = new FakeSource("a") { Fail = () => new ReauthenticationRequiredException("a", "invalid_grant") };
        var fine = new FakeSource("b", Msg("m1", account: "b"));
        var h = new Harness(null, [broken, fine]);
        using var _ = h;

        var summary = await h.Runner.RunOnceAsync(default);
        summary.AccountsFailed.ShouldBe(1);
        fine.Commits.ShouldBe(1);
        h.Alerts.Sent.Single().Title.ShouldBe("Sign in again: a");
        h.Alerts.Sent.Single().Priority.ShouldBe(AlertPriority.High);

        await h.Runner.RunOnceAsync(default);             // still broken, but not alerted again within the cooldown
        h.Alerts.Sent.Count.ShouldBe(1);

        h.Clock.Now = h.Clock.Now + CycleRunner.AlertCooldown + TimeSpan.FromMinutes(1);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Repeated_401s_alert_only_from_the_third_cycle_and_a_success_resets_the_count()
    {
        var refused = true;
        var source = new FakeSource("a") { Fail = () => refused ? new SourceUnauthorizedException("a", "refused") : null };
        var h = new Harness(null, [source]);
        using var _ = h;

        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();
        refused = false;
        await h.Runner.RunOnceAsync(default);             // success resets the run
        refused = true;
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Single().Title.ShouldBe("Access refused: a");
    }

    [Fact]
    public async Task An_unexpected_source_error_is_contained_to_that_account()
    {
        var bad = new FakeSource("a") { Fail = () => new InvalidOperationException("boom") };
        var good = new FakeSource("b", Msg("m1", account: "b"));
        var h = new Harness(null, [bad, good]);
        using var _ = h;
        var summary = await h.Runner.RunOnceAsync(default);
        (summary.AccountsFailed, good.Commits).ShouldBe((1, 1));
    }

    // ---------------- limits ----------------

    [Fact]
    public async Task The_per_cycle_limit_holds_the_checkpoint_and_the_rest_waits_for_the_next_cycle()
    {
        var source = new FakeSource("acct", Msg("m1"), Msg("m2", body: "Pay invoice 2 by 15/01/2027"), Msg("m3", body: "Pay invoice 3 by 15/01/2027"));
        using var h = With(source, config: [("Worker:MaxMessagesPerCycle", "2")]);

        var first = await h.Runner.RunOnceAsync(default);
        first.Processed.ShouldBe(2);
        source.Commits.ShouldBe(0);

        var second = await h.Runner.RunOnceAsync(default);   // m1 and m2 are final and skipped, m3 is new
        second.Processed.ShouldBe(1);
        source.Commits.ShouldBe(1);
        h.Store.Messages.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Filtered_messages_never_load_the_model()
    {
        using var h = With(new FakeSource("acct", Msg("m1", body: "Lunch?", subject: "Hi", from: "friend@unknown.example")));
        await h.Runner.RunOnceAsync(default);
        h.Host.Warms.ShouldBe(0);
    }

    [Fact]
    public async Task Native_invites_are_skipped_and_still_final()
    {
        var source = new FakeSource("acct", Msg("m1", calendar: true));
        using var h = With(source);
        var summary = await h.Runner.RunOnceAsync(default);
        summary.ByOutcome[MessageOutcome.SkippedNativeInvite].ShouldBe(1);
        source.Commits.ShouldBe(1);
    }

    [Fact]
    public async Task An_http_timeout_in_one_account_does_not_stop_the_others_or_the_heartbeat()
    {
        // A timeout surfaces as TaskCanceledException, which is an OperationCanceledException, but nobody asked to stop.
        var slow = new FakeSource("a") { Fail = () => new TaskCanceledException("the request timed out") };
        var good = new FakeSource("b", Msg("m1", account: "b"));
        var h = new Harness(null, [slow, good]);
        using var _ = h;

        var summary = await h.Runner.RunOnceAsync(default);
        (summary.AccountsFailed, good.Commits, summary.Processed).ShouldBe((1, 1, 1));
        File.Exists(h.HeartbeatPath).ShouldBeTrue();
    }

    [Fact]
    public async Task A_failing_alert_is_retried_next_cycle_because_it_never_started_the_cooldown()
    {
        var source = new FakeSource("a") { Fail = () => new ReauthenticationRequiredException("a", "invalid_grant") };
        var h = new Harness(null, [source]);
        using var _ = h;
        h.Alerts.Fail = new HttpRequestException("ntfy is down");

        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();

        h.Alerts.Fail = null;
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_heartbeat_is_refreshed_while_a_long_cycle_is_still_running()
    {
        var seen = new List<bool>();
        string? path = null;
        var source = new FakeSource("acct", Msg("m1"), Msg("m2", body: "Pay invoice 2 by 15/01/2027"), Msg("m3", body: "Pay invoice 3 by 15/01/2027"));
        using var h = new Harness(i => { seen.Add(path is not null && File.Exists(path)); return Result(Bill()); }, [source]);
        path = h.HeartbeatPath;
        await h.Runner.RunOnceAsync(default);
        seen.ShouldBe([true, true, true]);   // already written before the first extraction, and again after each message
    }

    // ---------------- model checks and sustained outages ----------------

    [Fact]
    public async Task A_missing_model_stops_the_cycle_with_a_clear_error_that_the_host_can_act_on()
    {
        using var h = With(new FakeSource("acct", Msg("m1")));
        h.Host.EnsureFails = new ModelNotInstalledException("typo:latest", ["real:latest"]);
        var ex = await Should.ThrowAsync<ModelNotInstalledException>(() => h.Runner.RunOnceAsync(default));
        ex.Message.ShouldContain("typo:latest");
        h.Store.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_model_is_checked_each_cycle_until_it_has_been_seen_once_and_then_not_again()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = With(source);
        h.Host.EnsureFails = new ExtractorUnavailableException("host is down");

        (await h.Runner.RunOnceAsync(default)).Aborted.ShouldBeTrue();
        (await h.Runner.RunOnceAsync(default)).Aborted.ShouldBeTrue();
        source.Enumerations.ShouldBe(0);
        h.Host.Ensures.ShouldBe(2);

        h.Host.EnsureFails = null;
        (await h.Runner.RunOnceAsync(default)).Processed.ShouldBe(1);
        await h.Runner.RunOnceAsync(default);
        h.Host.Ensures.ShouldBe(3);   // verified: no more checks
    }

    [Fact]
    public async Task A_sustained_ollama_outage_alerts_from_the_third_cycle_and_not_before()
    {
        using var h = With(new FakeSource("acct", Msg("m1")), _ => throw new ExtractorUnavailableException("down"));
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Single().Title.ShouldBe("Ollama unavailable");
        h.Alerts.Sent.Single().Priority.ShouldBe(AlertPriority.High);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Count.ShouldBe(1);   // the cooldown stops a repeat
    }

    [Fact]
    public async Task A_recovery_resets_the_outage_count()
    {
        var down = true;
        using var h = With(new FakeSource("acct", Msg("m1")), _ => down ? throw new ExtractorUnavailableException("down") : Result(Bill()));
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        down = false;
        await h.Runner.RunOnceAsync(default);   // recovers
        down = true;
        h.Store.Messages.Clear();
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_is_not_swallowed()
    {
        using var h = With(new FakeSource("acct", Msg("m1")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => h.Runner.RunOnceAsync(cts.Token));
    }

    [Fact]
    public async Task With_no_sources_the_cycle_still_writes_a_heartbeat()
    {
        using var h = new Harness();
        var summary = await h.Runner.RunOnceAsync(default);
        summary.Processed.ShouldBe(0);
        File.Exists(h.HeartbeatPath).ShouldBeTrue();
    }

    [Fact]
    public async Task A_heartbeat_write_failure_does_not_fail_the_cycle()
    {
        // A path that is a directory cannot be written as a file.
        var dir = Path.Combine(Path.GetTempPath(), "mr-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var h2 = With(new FakeSource("acct", Msg("m1")), config: [("Worker:HeartbeatPath", dir)]);
            (await h2.Runner.RunOnceAsync(default)).Processed.ShouldBe(1);
        }
        finally { Directory.Delete(dir, true); }
    }
}
