using Microsoft.Extensions.DependencyInjection;
using static MailReminder.Core.Tests.Harness;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class LiveWriteTests
{
    private static readonly string BillKey = DedupeKey.Compute(ValidBill(reference: "INV-2027 0042", counterparty: "Energy Co"));

    private static Task<MessageCommit> Live(Harness h, MailItem mail, int prior = 0) =>
        h.Pipeline.ProcessAsync(mail, new PipelineState(dryRun: false), prior, default);

    /// <summary>Resolves the spouse only, with no suggestion of its own.</summary>
    private sealed class SpouseOnlyPolicy : IInvitePolicy
    {
        public IReadOnlyList<Attendee> Resolve(ValidatedItem item, MailItem source) => Decide(item, source).Attendees;
        public InviteDecision Decide(ValidatedItem item, MailItem source) => new([new Attendee(InviteRole.Spouse)], false);
    }

    private sealed class FixedPolicy : IInvitePolicy
    {
        public IReadOnlyList<Attendee> Resolve(ValidatedItem item, MailItem source) => Decide(item, source).Attendees;
        public InviteDecision Decide(ValidatedItem item, MailItem source) => new([new Attendee(InviteRole.Spouse), new Attendee(InviteRole.Work)], true);
    }

    // ---------------- what gets written ----------------

    [Fact]
    public async Task An_accepted_bill_becomes_one_all_day_event_in_the_main_category()
    {
        using var h = new Harness();
        var c = await Live(h, Msg("m1"));

        c.Message.Outcome.ShouldBe(MessageOutcome.Written);
        var e = h.Sink.Created.Single();
        (e.Kind, e.IsAllDay, e.TimeZone, e.ShowAs).ShouldBe((ItemKind.Bill, true, "Australia/Sydney", EventShowAs.Free));
        e.Start.ShouldBe(new DateTime(2027, 1, 15));
        e.End.ShouldBe(new DateTime(2027, 1, 16));
        e.Categories.ShouldBe(["Auto-Reminder"]);
        e.ReminderMinutesBeforeStart.ShouldBe(2340);   // 2 days before, at 09:00
        e.DedupeKey.ShouldBe(BillKey);

        var r = c.Items.Single().Reminder!;
        (r.Status, r.GraphEventId, r.DedupeKey).ShouldBe((ReminderStatus.Created, "event-1", BillKey));
    }

    [Fact]
    public async Task An_accepted_appointment_is_a_timed_busy_event_with_a_week_reminder()
    {
        using var h = new Harness(_ => Result(Appointment(dateText: "Friday 15 January at 10:30am")));
        var mail = Msg("m1", body: "Your appointment is Friday 15 January at 10:30am.", subject: "Appointment", from: "reception@dentist.example");
        await Live(h, mail);

        var e = h.Sink.Created.Single();
        (e.Kind, e.IsAllDay, e.ShowAs, e.ReminderMinutesBeforeStart).ShouldBe((ItemKind.Appointment, false, EventShowAs.Busy, 10080));
        (e.Start, e.End).ShouldBe((new DateTime(2027, 1, 15, 10, 30, 0), new DateTime(2027, 1, 15, 11, 0, 0)));
        e.Location.ShouldBe("12 Example St");
    }

    [Fact]
    public async Task A_review_item_is_written_only_to_the_review_category_and_is_recorded_as_review()
    {
        using var h = new Harness(_ => Result(Bill(reference: "NOPE")));
        var c = await Live(h, Msg("m1"));

        c.Message.Outcome.ShouldBe(MessageOutcome.Review);
        h.Sink.Created.Single().Categories.ShouldBe(["Auto-Reminder: Review"]);
        var r = c.Items.Single().Reminder!;
        (r.Status, r.GraphEventId).ShouldBe((ReminderStatus.Review, "event-1"));
    }

    [Fact]
    public async Task A_rejected_item_writes_nothing()
    {
        using var h = new Harness(_ => Result(Bill(dateText: "20/02/2027")));   // the date words are not in the email
        var c = await Live(h, Msg("m1"));
        c.Message.Outcome.ShouldBe(MessageOutcome.Rejected);
        h.Sink.Calls.ShouldBeEmpty();
        c.Items.Single().Reminder.ShouldBeNull();
    }

    [Fact]
    public async Task Messages_that_are_skipped_or_have_no_items_write_nothing()
    {
        using var h = new Harness(_ => Result());
        await Live(h, Msg("native", calendar: true));
        await Live(h, Msg("filtered", body: "Lunch?", subject: "Hi", from: "friend@unknown.example"));
        await Live(h, Msg("empty"));
        h.Sink.Calls.ShouldBeEmpty();
    }

    // ---------------- idempotency ----------------

    [Fact]
    public async Task A_bill_the_database_already_has_an_event_for_is_not_written_again()
    {
        using var h = new Harness();
        h.Store.Reminders[BillKey] = new ReminderRecord(BillKey, ReminderStatus.Created, "existing-event");
        var c = await Live(h, Msg("m2"));

        h.Sink.Calls.ShouldBeEmpty();
        c.Items.Single().Reminder!.GraphEventId.ShouldBe("existing-event");
    }

    [Fact]
    public async Task A_shadow_row_is_not_a_written_event_so_the_event_is_created_and_the_row_upgraded()
    {
        using var h = new Harness();
        h.Store.Reminders[BillKey] = new ReminderRecord(BillKey, ReminderStatus.Shadow, null);

        var c = await Live(h, Msg("m1"));
        h.Sink.Created.Count.ShouldBe(1);
        await h.Store.CommitMessageAsync(c, default);
        h.Store.Reminders[BillKey].ShouldBe(new ReminderRecord(BillKey, ReminderStatus.Created, "event-1"));
    }

    [Fact]
    public async Task When_the_database_was_lost_the_calendars_own_lookup_prevents_a_duplicate()
    {
        using var h = new Harness();
        h.Sink.Existing = evt => evt.DedupeKey == BillKey ? "found-in-calendar" : null;   // the sink's extended-property lookup
        var c = await Live(h, Msg("m1"));

        h.Sink.Created.ShouldBeEmpty();
        c.Items.Single().Reminder!.GraphEventId.ShouldBe("found-in-calendar");
    }

    [Fact]
    public async Task Two_items_with_the_same_key_in_one_message_make_one_event()
    {
        using var h = new Harness(_ => Result(Bill(), Bill()));
        var c = await Live(h, Msg("m1"));
        h.Sink.Calls.Count.ShouldBe(1);
        c.Items.Select(i => i.Reminder!.GraphEventId).ShouldBe(["event-1", "event-1"]);
    }

    [Fact]
    public async Task Replaying_a_processed_message_through_the_store_adds_no_second_event()
    {
        using var h = new Harness();
        var first = await Live(h, Msg("m1"));
        await h.Store.CommitMessageAsync(first, default);

        var again = await Live(h, Msg("m1"));
        await h.Store.CommitMessageAsync(again, default);
        h.Sink.Created.Count.ShouldBe(1);
        h.Store.Reminders.Count.ShouldBe(1);
    }

    // ---------------- invites: only roles switched on in config reach an event ----------------

    private static Harness ApptHarness(params (string, string?)[] config) =>
        new(_ => Result(Appointment(dateText: "Friday 15 January at 10:30am")), null,
            services => services.AddSingleton<IInvitePolicy>(new FixedPolicy()), config);

    private static MailItem ApptMail() =>
        Msg("m1", body: "Your appointment is Friday 15 January at 10:30am.", subject: "Appointment", from: "reception@dentist.example");

    [Fact]
    public async Task With_both_roles_switched_off_the_event_has_no_attendees_and_keeps_its_normal_body_but_the_roles_are_recorded()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "false"), ("Invitees:Work:Enabled", "false"));
        var c = await Live(h, ApptMail());

        var e = h.Sink.Created.Single();
        e.Attendees.ShouldBeEmpty();
        e.Body.ShouldNotBe(EventBuilder.WorkBody);   // the fixed work line is only for events the work account can read
        e.Body.ShouldContain("Counterparty:");
        c.Items.Single().Reminder!.Attendees.ShouldBe([InviteRole.Spouse, InviteRole.Work]);   // still recorded, so shadow review shows who would be invited
    }

    [Fact]
    public async Task Only_the_roles_switched_on_are_added_to_the_event()
    {
        using var workOnly = ApptHarness(("Invitees:Spouse:Enabled", "false"), ("Invitees:Work:Enabled", "true"));
        await Live(workOnly, ApptMail());
        workOnly.Sink.Created.Single().Attendees.Select(a => a.Role).ShouldBe([InviteRole.Work]);

        using var spouseOnly = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "false"));
        await Live(spouseOnly, ApptMail());
        spouseOnly.Sink.Created.Single().Attendees.Select(a => a.Role).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public async Task With_the_work_account_invited_the_event_body_is_only_the_fixed_line()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "true"));
        await Live(h, ApptMail());
        var e = h.Sink.Created.Single();
        e.Attendees.Select(a => a.Role).ShouldBe([InviteRole.Spouse, InviteRole.Work], ignoreOrder: true);
        e.Body.ShouldBe(EventBuilder.WorkBody);   // no amount, reference or sender detail where the work account can read it
    }

    // ---------------- what the database says about invites ----------------

    [Fact]
    public async Task A_freshly_created_event_records_who_was_actually_invited_apart_from_who_the_policy_resolved()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "false"), ("Invitees:Work:Enabled", "true"));
        var c = await Live(h, ApptMail());
        var r = c.Items.Single().Reminder!;
        r.Attendees.ShouldBe([InviteRole.Spouse, InviteRole.Work]);   // resolved
        r.Invited.ShouldBe([InviteRole.Work]);                         // really on the event
    }

    [Fact]
    public async Task An_event_that_already_existed_in_the_calendar_invited_nobody_now()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "true"));
        h.Sink.Existing = _ => "found-in-calendar";   // for example the database was lost and restored
        var c = await Live(h, ApptMail());
        var r = c.Items.Single().Reminder!;
        (r.GraphEventId, r.Invited).ShouldBe(("found-in-calendar", null));
        h.Sink.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_reminder_the_database_already_has_an_event_for_invites_nobody_again()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "true"));
        var first = await Live(h, ApptMail());
        await h.Store.CommitMessageAsync(first, default);

        var again = await Live(h, ApptMail());
        h.Sink.Created.Count.ShouldBe(1);
        again.Items.Single().Reminder!.Invited.ShouldBeNull();
    }

    [Fact]
    public async Task In_dry_run_nothing_is_recorded_as_invited()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "true"));
        var c = await h.Pipeline.ProcessAsync(ApptMail(), new PipelineState(dryRun: true), 0, default);
        c.Items.Single().Reminder!.Invited.ShouldBeNull();
    }

    [Fact]
    public async Task A_resolved_spouse_who_is_switched_off_becomes_a_suggestion_in_the_event_body()
    {
        using var h = new Harness(_ => Result(Appointment(dateText: "Friday 15 January at 10:30am")), null,
            services => services.AddSingleton<IInvitePolicy>(new SpouseOnlyPolicy()),
            ("Invitees:Spouse:Enabled", "false"), ("Invitees:Work:Enabled", "false"));
        await Live(h, ApptMail());
        var e = h.Sink.Created.Single();
        e.Attendees.ShouldBeEmpty();
        e.Body.ShouldContain("Suggested: invite Sam");
    }

    [Fact]
    public async Task Both_roles_are_off_by_default_in_a_fresh_configuration()
    {
        var fresh = new InviteesOptions();
        (fresh.Spouse.Enabled, fresh.Work.Enabled).ShouldBe((false, false));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task In_dry_run_no_calendar_is_touched_whatever_is_switched_on()
    {
        using var h = ApptHarness(("Invitees:Spouse:Enabled", "true"), ("Invitees:Work:Enabled", "true"));
        var c = await h.Pipeline.ProcessAsync(ApptMail(), new PipelineState(dryRun: true), 0, default);
        h.Sink.Calls.ShouldBeEmpty();
        c.Items.Single().Reminder!.Attendees.ShouldBe([InviteRole.Spouse, InviteRole.Work]);
    }

    [Fact]
    public async Task A_review_item_is_never_invited_whatever_the_policy_says()
    {
        using var h = new Harness(_ => Result(Appointment(dateText: "Friday 15 January at 10:30am", confidence: 0.5)), null,
            services => services.AddSingleton<IInvitePolicy>(new FixedPolicy()));
        await Live(h, ApptMail());
        var e = h.Sink.Created.Single();
        e.Categories.ShouldBe(["Auto-Reminder: Review"]);
        e.Attendees.ShouldBeEmpty();
    }

    // ---------------- failures ----------------

    [Fact]
    public async Task A_transient_calendar_failure_is_not_recorded_so_the_message_is_retried()
    {
        using var h = new Harness();
        h.Sink.Fail = new CalendarWriteException("503", transient: true);
        await Should.ThrowAsync<CalendarWriteException>(() => Live(h, Msg("m1")));
    }

    [Fact]
    public async Task A_permanent_calendar_failure_counts_an_attempt_and_can_be_parked()
    {
        using var h = new Harness();
        h.Sink.Fail = new CalendarWriteException("400", transient: false);
        var c = await Live(h, Msg("m1"), prior: 1);
        (c.Message.Outcome, c.Message.Attempts, c.Message.LastError).ShouldBe((MessageOutcome.Error, 2, nameof(CalendarWriteException)));
        c.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sign_in_problem_from_the_calendar_is_not_swallowed_as_a_bad_message()
    {
        using var h = new Harness();
        h.Sink.Fail = new ReauthenticationRequiredException("acct", "invalid_grant");
        await Should.ThrowAsync<ReauthenticationRequiredException>(() => Live(h, Msg("m1")));
    }

    [Fact]
    public async Task A_calendar_outage_leaves_the_message_and_the_checkpoint_alone_until_it_recovers()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = new Harness(null, [source], config: [("Worker:DryRun", "false")]);
        h.Sink.Fail = new CalendarWriteException("503", transient: true);

        var summary = await h.Runner.RunOnceAsync(default);
        (summary.AccountsFailed, source.Commits).ShouldBe((1, 0));
        h.Store.Messages.ShouldBeEmpty();

        h.Sink.Fail = null;
        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Outcome.ShouldBe(MessageOutcome.Written);
        source.Commits.ShouldBe(1);
    }

    [Fact]
    public async Task A_missing_calendar_permission_stops_the_account_and_alerts_and_never_parks_the_mail()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = new Harness(null, [source], config: [("Worker:DryRun", "false")]);
        h.Sink.Fail = new SourceUnauthorizedException("acct", "403: grant Calendars.ReadWrite");

        for (var i = 0; i < 4; i++) await h.Runner.RunOnceAsync(default);

        h.Store.Messages.ShouldBeEmpty();        // not recorded, so not parked, whatever number of cycles
        source.Commits.ShouldBe(0);              // the checkpoint never moved past it
        h.Alerts.Sent.Single().Title.ShouldBe("Access refused: acct");

        h.Sink.Fail = null;                      // consent fixed
        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Outcome.ShouldBe(MessageOutcome.Written);
        h.Sink.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_message_the_calendar_keeps_refusing_transiently_eventually_counts_attempts_and_is_parked()
    {
        var source = new FakeSource("acct", Msg("poison"));
        using var h = new Harness(null, [source], config: [("Worker:DryRun", "false")]);
        h.Sink.Fail = new CalendarWriteException("500", transient: true);

        for (var i = 0; i < CycleRunner.TransientFailuresBeforeAttempts; i++) await h.Runner.RunOnceAsync(default);
        h.Store.Messages.ShouldBeEmpty();        // looks like an outage so far: nothing is recorded
        source.Commits.ShouldBe(0);

        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "poison")].Attempts.ShouldBe(1);
        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);

        h.Store.Messages[("acct", "poison")].IsFinal.ShouldBeTrue();
        source.Commits.ShouldBe(1);              // parked: the account moves on
        h.Alerts.Sent.ShouldContain(a => a.Title == "Message parked");
    }

    [Fact]
    public async Task A_success_clears_a_messages_transient_streak()
    {
        var failing = true;
        var source = new FakeSource("acct", Msg("m1"));
        using var h = new Harness(null, [source], config: [("Worker:DryRun", "false")]);
        h.Sink.Fail = new CalendarWriteException("500", transient: true);
        for (var i = 0; i < CycleRunner.TransientFailuresBeforeAttempts - 1; i++) await h.Runner.RunOnceAsync(default);

        h.Sink.Fail = null; failing = false;
        await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "m1")].Outcome.ShouldBe(MessageOutcome.Written);
        failing.ShouldBeFalse();
    }

    [Fact]
    public async Task An_account_that_keeps_failing_alerts_from_the_third_cycle_and_a_success_resets_the_count()
    {
        var source = new FakeSource("acct", Msg("m1"));
        using var h = new Harness(null, [source], config: [("Worker:DryRun", "false")]);
        h.Sink.Fail = new CalendarWriteException("503", transient: true);

        await h.Runner.RunOnceAsync(default);
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.ShouldBeEmpty();
        await h.Runner.RunOnceAsync(default);
        h.Alerts.Sent.Single().Title.ShouldBe("Account keeps failing: acct");
    }

    [Fact]
    public async Task Live_cycles_count_written_messages_and_a_repeated_bill_makes_one_event()
    {
        // The same bill arrives twice (a reminder email). Both messages are Written, but only one event exists.
        using var h = new Harness(null, [new FakeSource("acct", Msg("m1"), Msg("m2"))], config: [("Worker:DryRun", "false")]);
        var summary = await h.Runner.RunOnceAsync(default);
        summary.ByOutcome.Keys.ShouldNotContain(MessageOutcome.Shadow);
        summary.ByOutcome[MessageOutcome.Written].ShouldBe(2);
        h.Sink.Created.Count.ShouldBe(1);
    }
}
