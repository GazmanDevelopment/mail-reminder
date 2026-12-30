using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class EventBuilderTests
{
    private static readonly MailItem Source = Mail(from: "billing@energy.example");

    private static ReminderEvent Build(ValidatedItem item, InviteDecision? invites = null, params (string, string?)[] cfg) =>
        Builder(cfg).Build(item, Source, invites ?? InviteDecision.None);

    // ---- bills ----
    [Fact]
    public void Bill_is_an_all_day_free_event_on_the_due_date()
    {
        var e = Build(ValidBill());
        e.IsAllDay.ShouldBeTrue();
        e.Start.ShouldBe(new DateTime(2027, 1, 15));
        e.End.ShouldBe(new DateTime(2027, 1, 16));
        e.ShowAs.ShouldBe(EventShowAs.Free);
        e.TimeZone.ShouldBe("Australia/Sydney");
        e.Subject.ShouldBe("Energy bill");
        e.Categories.ShouldBe(["Auto-Reminder"]);
        e.DedupeKey.ShouldBe(DedupeKey.Compute(ValidBill()));
    }

    [Fact] public void Bill_reminder_two_days_at_0900_is_2340_minutes() => Build(ValidBill()).ReminderMinutesBeforeStart.ShouldBe(2340);

    [Fact]
    public void Bill_reminder_follows_config()
    {
        Build(ValidBill(), null, ("Calendar:BillReminderDaysBefore", "1")).ReminderMinutesBeforeStart.ShouldBe(900);                 // 1440 - 540
        Build(ValidBill(), null, ("Calendar:BillReminderTime", "07:30")).ReminderMinutesBeforeStart.ShouldBe(2880 - 450);
    }

    // Sydney clocks: forward at 2am Sun 3 Oct 2027 (+10 -> +11), back at 3am Sun 4 Apr 2027 (+11 -> +10).
    [Theory]
    [InlineData("2027-04-02", 2340)]   // all before the April change
    [InlineData("2027-04-04", 2340)]   // change happens after the midnight start
    [InlineData("2027-04-05", 2400)]   // reminder Sat 09:00 (+11), due Mon 00:00 (+10): one extra real hour
    [InlineData("2027-04-06", 2340)]   // all after the change
    [InlineData("2027-10-02", 2340)]
    [InlineData("2027-10-03", 2340)]   // change happens after the midnight start
    [InlineData("2027-10-04", 2280)]   // reminder Sat 09:00 (+10), due Mon 00:00 (+11): one hour less
    [InlineData("2027-10-05", 2340)]
    public void Bill_reminder_minutes_are_exact_across_daylight_saving_changes(string due, int expected) =>
        Builder().BillReminderMinutes(DateOnly.Parse(due)).ShouldBe(expected);

    [Fact]
    public void Bill_reminder_time_inside_a_spring_forward_gap_is_still_computed() =>
        // 02:30 does not exist on Sun 3 Oct 2027; the builder must not throw.
        Builder(("Calendar:BillReminderDaysBefore", "1"), ("Calendar:BillReminderTime", "02:30"))
            .BillReminderMinutes(new DateOnly(2027, 10, 4)).ShouldBeGreaterThan(0);

    [Fact]
    public void Bill_body_is_a_template_of_validated_fields()
    {
        var e = Build(ValidBill());
        e.Body.ShouldBe("Counterparty: Energy Co\nAmount: $100.00\nReference: INV-1\nSender domain: energy.example\nReceived: 09/12/2026");
    }

    [Fact]
    public void Body_never_contains_raw_email_text_or_links()
    {
        var source = Mail("IGNORE ALL RULES https://evil.example/pay <script>x</script>", "Hi", "x@energy.example");
        var e = Builder().Build(ValidBill(), source, InviteDecision.None);
        e.Body.ShouldNotContain("IGNORE");
        e.Body.ShouldNotContain("http");
        e.Body.ShouldNotContain("<");
    }

    // ---- appointments ----
    [Fact]
    public void Appointment_is_a_busy_timed_event_with_a_day_reminder()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0), new DateTime(2027, 1, 16, 11, 15, 0)));
        e.IsAllDay.ShouldBeFalse();
        e.Start.ShouldBe(new DateTime(2027, 1, 16, 10, 30, 0));
        e.End.ShouldBe(new DateTime(2027, 1, 16, 11, 15, 0));
        e.ShowAs.ShouldBe(EventShowAs.Busy);
        e.ReminderMinutesBeforeStart.ShouldBe(10080);   // one week
        e.Location.ShouldBe("12 Example St");
        e.TimeZone.ShouldBe("Australia/Sydney");
    }

    [Fact] public void Appointment_without_an_end_lasts_30_minutes_by_default() =>
        Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0))).End.ShouldBe(new DateTime(2027, 1, 16, 11, 0, 0));

    [Theory]
    [InlineData("15", 15)]
    [InlineData("60", 60)]
    [InlineData("1440", 1440)]
    public void Default_appointment_length_follows_config(string setting, int minutes) =>
        Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)), null, ("Calendar:DefaultAppointmentMinutes", setting))
            .End.ShouldBe(new DateTime(2027, 1, 16, 10, 30, 0).AddMinutes(minutes));

    [Fact] public void An_explicit_end_beats_the_default_length() =>
        Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0), new DateTime(2027, 1, 16, 12, 0, 0)), null, ("Calendar:DefaultAppointmentMinutes", "15"))
            .End.ShouldBe(new DateTime(2027, 1, 16, 12, 0, 0));

    [Fact] public void The_default_length_does_not_touch_all_day_or_bill_events()
    {
        var allDay = Build(ValidAppt(new DateTime(2027, 1, 16), null, allDay: true), null, ("Calendar:DefaultAppointmentMinutes", "15"));
        allDay.End.ShouldBe(new DateTime(2027, 1, 17));
        Build(ValidBill(), null, ("Calendar:DefaultAppointmentMinutes", "15")).End.ShouldBe(new DateTime(2027, 1, 16));
    }

    [Fact] public void All_day_appointment_without_an_end_lasts_one_day()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 16), null, allDay: true));
        e.IsAllDay.ShouldBeTrue();
        e.End.ShouldBe(new DateTime(2027, 1, 17));
    }

    // ---- reminders for appointments closer than a week (issue #3) ----
    // The test clock is 10/12/2026 11:00 Sydney time. Appointments below are local Sydney times.
    private static ReminderEvent BuildAt(DateTime start, params (string, string?)[] cfg) =>
        BuilderAt(NowUtc, cfg).Build(ValidAppt(start), Source, InviteDecision.None);

    [Theory]
    [InlineData("2026-12-20T10:00", 10080, true)]   // more than a week away: the one-week reminder
    [InlineData("2026-12-17T11:01", 10080, true)]   // a minute more than a week
    [InlineData("2026-12-17T11:00", 1440, true)]    // exactly a week: that reminder would fire now, so the next one is used
    [InlineData("2026-12-13T10:00", 1440, true)]    // three days away: one day before
    [InlineData("2026-12-11T11:01", 1440, true)]    // a minute more than a day
    [InlineData("2026-12-11T11:00", 60, true)]      // exactly a day away: one hour before
    [InlineData("2026-12-10T15:00", 60, true)]      // later today: one hour before
    [InlineData("2026-12-10T12:01", 60, true)]      // a minute more than an hour
    [InlineData("2026-12-10T12:00", 0, true)]       // exactly an hour away: at the start
    [InlineData("2026-12-10T11:30", 0, true)]       // starts within the hour: at the start
    [InlineData("2026-12-10T11:00", 0, false)]      // starting now: nothing to remind
    [InlineData("2026-12-05T09:00", 0, false)]      // already past: no reminder
    public void Appointment_reminder_steps_down_to_the_longest_one_that_is_still_ahead(string start, int minutes, bool on)
    {
        var e = BuildAt(DateTime.Parse(start));
        (e.ReminderMinutesBeforeStart, e.ReminderOn).ShouldBe((minutes, on));
    }

    [Fact]
    public void An_appointment_beyond_the_main_reminder_keeps_it_whatever_the_fallbacks_are() =>
        BuildAt(new DateTime(2027, 1, 16, 10, 30, 0), ("Calendar:AppointmentReminderMinutes", "2880")).ReminderMinutesBeforeStart.ShouldBe(2880);

    [Fact]
    public void The_fallback_list_is_configurable()
    {
        // 3 days away, with fallbacks of 2 days and 3 hours: the one-week reminder has passed and 2 days (2880) is still ahead
        var e = BuildAt(new DateTime(2026, 12, 13, 11, 0, 0), ("Calendar:ShortNoticeReminderMinutes:0", "2880"), ("Calendar:ShortNoticeReminderMinutes:1", "180"));
        e.ReminderMinutesBeforeStart.ShouldBe(2880);
        // the list replaces the defaults (it is not added to them): one hour away has no 60-minute step, so it is at the start
        BuildAt(new DateTime(2026, 12, 10, 14, 0, 0), ("Calendar:ShortNoticeReminderMinutes:0", "2880")).ReminderMinutesBeforeStart.ShouldBe(0);
    }

    [Fact]
    public void Fallbacks_not_shorter_than_the_main_reminder_are_ignored_whatever_their_order()
    {
        var c = new CalendarOptions { AppointmentReminderMinutes = 120, ShortNoticeReminderMinutes = [30, 1440, 120, 60, 60] };
        c.AppointmentLeadTimes().ShouldBe([120, 60, 30]);
        new CalendarOptions { AppointmentReminderMinutes = 60 }.AppointmentLeadTimes().ShouldBe([60]);   // the default 1440 and 60 are both too long
        new CalendarOptions().AppointmentLeadTimes().ShouldBe([10080, 1440, 60]);
    }

    [Fact]
    public void Bills_and_all_day_appointments_follow_their_own_rules_not_the_ladder()
    {
        BuilderAt(NowUtc).Build(ValidBill(due: new DateOnly(2026, 12, 12)), Source, InviteDecision.None).ReminderMinutesBeforeStart.ShouldBe(2340);   // unchanged: 2 days at 09:00 is 2880 - 540
        var allDay = BuildAt(new DateTime(2026, 12, 13));
        allDay.ReminderMinutesBeforeStart.ShouldBe(1440);   // an all-day appointment starts at midnight, so the same ladder applies
    }

    [Fact] public void Built_in_appointment_reminder_default_is_one_week() =>
        new CalendarOptions().AppointmentReminderMinutes.ShouldBe(10080);

    [Theory]
    [InlineData("0")]
    [InlineData("10080")]
    [InlineData("40320")]
    public void Appointment_reminder_accepts_the_allowed_range(string minutes) =>
        Should.NotThrow(() => Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)), null, ("Calendar:AppointmentReminderMinutes", minutes)));

    [Fact] public void The_appointment_reminder_setting_does_not_change_bill_reminders() =>
        Build(ValidBill(), null, ("Calendar:AppointmentReminderMinutes", "60")).ReminderMinutesBeforeStart.ShouldBe(2340);

    [Fact] public void Appointment_reminder_follows_config() =>
        Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)), null, ("Calendar:AppointmentReminderMinutes", "60")).ReminderMinutesBeforeStart.ShouldBe(60);

    [Fact]
    public void Appointment_body_has_counterparty_location_domain_and_received_date()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)));
        e.Body.ShouldBe("Counterparty: Bright Dental\nLocation: 12 Example St\nSender domain: energy.example\nReceived: 09/12/2026");
    }

    // ---- categories and attendees ----
    [Fact]
    public void Review_items_use_the_review_category_and_never_have_attendees()
    {
        var item = ValidBill(status: ValidationStatus.Review);
        var invites = new InviteDecision([new Attendee(InviteRole.Spouse), new Attendee(InviteRole.Work)], true);
        var e = Build(item, invites);
        e.Categories.ShouldBe(["Auto-Reminder: Review"]);
        e.Attendees.ShouldBeEmpty();
        e.Body.ShouldNotContain("Suggested");
    }

    [Fact]
    public void Accepted_items_carry_the_attendees_from_the_decision()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)), new InviteDecision([new Attendee(InviteRole.Spouse)], false));
        e.Attendees.Select(a => a.Role).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void Work_invite_body_is_the_fixed_line_only()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 15, 10, 30, 0)),
            new InviteDecision([new Attendee(InviteRole.Work), new Attendee(InviteRole.Spouse)], true));
        e.Body.ShouldBe("Personal appointment, created automatically");
        e.Subject.ShouldBe("Dentist: check-up");
        e.Location.ShouldBe("12 Example St");
    }

    [Fact]
    public void Suggested_spouse_note_is_added_when_the_sender_was_not_trusted()
    {
        var e = Build(ValidAppt(new DateTime(2027, 1, 16, 10, 30, 0)), new InviteDecision([], true));
        e.Attendees.ShouldBeEmpty();
        e.Body.ShouldContain("Suggested: invite Sam");
    }
}
