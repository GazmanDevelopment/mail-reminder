using Microsoft.Extensions.DependencyInjection;
using static MailReminder.Core.Tests.Harness;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class DuplicateMatcherTests
{
    [Theory]
    [InlineData("TGI Fridays", "tgi fridays")]
    [InlineData("TGI Friday's", "tgi fridays")]                   // an apostrophe is dropped, not turned into a gap
    [InlineData("T.G.I. Friday\u2019s!", "t g i fridays")]
    [InlineData("The Bright Dental Pty Ltd", "bright dental")]
    [InlineData("  Energy   Co  ", "energy co")]
    [InlineData("Smith & Sons", "smith sons")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Names_are_cleaned_for_comparison(string? raw, string expected) => DuplicateMatcher.NormaliseParty(raw).ShouldBe(expected);

    [Theory]
    [InlineData("TGI Fridays", "TGI Friday's", true)]
    [InlineData("TGI Fridays", "tgi fridays gosford", true)]       // the same name with a place added
    [InlineData("Bright Dental Pty Ltd", "Bright Dental", true)]
    [InlineData("Bright Dental", "Bright Dentists", false)]         // a different word is a different name: no stemming
    [InlineData("Dr Smith", "Dr Jones", false)]
    [InlineData("Dr", "Dr Jones", false)]                           // too short to mean anything
    [InlineData("Mr", "Mr Smith", false)]
    [InlineData("Sydney Water", "Sydney Dental", false)]
    [InlineData("", "Bright Dental", false)]
    [InlineData("", "", false)]
    public void Names_match_when_one_is_the_other_plus_more_words(string a, string b, bool expected)
    {
        DuplicateMatcher.SameParty(DuplicateMatcher.NormaliseParty(a), DuplicateMatcher.NormaliseParty(b)).ShouldBe(expected);
        DuplicateMatcher.SameParty(DuplicateMatcher.NormaliseParty(b), DuplicateMatcher.NormaliseParty(a)).ShouldBe(expected);   // either way round
    }

    private static ItemMatch Appt(string party, string at) => new(ItemKind.Appointment, DuplicateMatcher.NormaliseParty(party), at);

    [Theory]
    [InlineData("2027-01-15T18:30", "2027-01-15T18:30", 30, true)]   // the very same time
    [InlineData("2027-01-15T18:30", "2027-01-15T18:00", 30, true)]   // exactly the window
    [InlineData("2027-01-15T18:30", "2027-01-15T19:00", 30, true)]
    [InlineData("2027-01-15T18:30", "2027-01-15T19:01", 30, false)]  // a minute outside it
    [InlineData("2027-01-15T09:00", "2027-01-15T15:00", 30, false)]  // a morning and an afternoon visit stay separate
    [InlineData("2027-01-15T18:30", "2027-01-15T18:31", 0, false)]   // a window of 0 means the same minute only
    [InlineData("2027-01-15T18:30", "2027-01-15T18:30", 0, true)]
    [InlineData("2027-01-15T23:50", "2027-01-16T00:10", 30, true)]   // a booking either side of midnight is still 20 minutes apart
    [InlineData("2027-01-15T18:30", "2027-01-16T18:30", 240, false)]
    public void Appointments_match_when_close_in_time(string a, string b, int window, bool expected) =>
        DuplicateMatcher.Similar(Appt("TGI Fridays", a), Appt("TGI Fridays Gosford", b), window).ShouldBe(expected);

    [Fact]
    public void Appointments_with_different_names_never_match_however_close()
    {
        DuplicateMatcher.Similar(Appt("Bright Dental", "2027-01-15T10:00"), Appt("Smith Physio", "2027-01-15T10:00"), 240).ShouldBeFalse();
    }

    [Fact]
    public void A_bill_is_not_an_appointment()
    {
        var bill = new ItemMatch(ItemKind.Bill, "bright dental", "2027-01-15T10:00");
        DuplicateMatcher.Similar(bill, Appt("Bright Dental", "2027-01-15T10:00"), 30).ShouldBeFalse();
    }

    private static ItemMatch Bill(string due, string? amount, string? reference, string party = "Energy Co") =>
        new(ItemKind.Bill, DuplicateMatcher.NormaliseParty(party), due, amount, reference);

    [Theory]
    [InlineData("2027-01-15", "100.00", "inv1", "2027-01-15", "100.00", "inv1", true)]
    [InlineData("2027-01-15", "100.00", "inv1", "2027-01-15", null, null, false)]      // the other email gives neither: nothing to say it is the same bill
    [InlineData("2027-01-15", null, null, "2027-01-15", null, null, false)]            // neither email gives either
    [InlineData("2027-01-15", "100.00", null, "2027-01-15", "100.00", "inv1", true)]   // the amount agrees and nothing disagrees
    [InlineData("2027-01-15", null, "inv1", "2027-01-15", null, "inv1", true)]         // the reference agrees
    [InlineData("2027-01-15", "100.00", null, "2027-01-15", null, "inv1", false)]      // each gives something the other lacks: no overlap
    [InlineData("2027-01-15", "100.00", "inv1", "2027-01-15", "250.00", "inv1", false)]  // two different amounts: two bills
    [InlineData("2027-01-15", "100.00", "inv1", "2027-01-15", "100.00", "inv2", false)]  // two different references
    [InlineData("2027-01-15", "100.00", "inv1", "2027-01-16", "100.00", "inv1", false)]  // a different due date
    public void Bills_match_on_due_date_and_whatever_amount_and_reference_both_give(string d1, string? a1, string? r1, string d2, string? a2, string? r2, bool expected) =>
        DuplicateMatcher.Similar(Bill(d1, a1, r1), Bill(d2, a2, r2, "Energy Co Pty Ltd"), 30).ShouldBe(expected);

    [Fact]
    public void The_stored_range_covers_the_window_for_appointments_and_the_exact_date_for_bills()
    {
        DuplicateMatcher.AtRange(Appt("x", "2027-01-15T10:00"), 30).ShouldBe(("2027-01-15T09:30", "2027-01-15T10:30"));
        DuplicateMatcher.AtRange(Bill("2027-01-15", null, null), 30).ShouldBe(("2027-01-15", "2027-01-15"));
    }

    [Theory]
    [InlineData("TGI Fridays dinner", "TGI Fridays", true)]
    [InlineData("Dinner @ TGI Friday's", "TGI Fridays", true)]
    [InlineData("Dentist: check-up", "Bright Dental", false)]
    [InlineData("Dinner", "TGI Fridays", false)]
    [InlineData("Lunch with Dr", "Dr", false)]
    [InlineData("anything", "", false)]
    public void A_calendar_subject_mentions_a_name_when_it_has_all_its_words(string subject, string party, bool expected) =>
        DuplicateMatcher.SubjectMentions(subject, DuplicateMatcher.NormaliseParty(party)).ShouldBe(expected);

    [Fact]
    public void A_match_is_built_from_a_validated_item()
    {
        DuplicateMatcher.For(ValidAppt(new DateTime(2027, 1, 15, 18, 30, 0))).ShouldBe(new ItemMatch(ItemKind.Appointment, "bright dental", "2027-01-15T18:30"));
        DuplicateMatcher.For(ValidBill(reference: "INV-1 0042", amount: 100m, due: new DateOnly(2027, 1, 15)))
            .ShouldBe(new ItemMatch(ItemKind.Bill, "energy co", "2027-01-15", "100.00", "inv10042"));
    }
}

public class DuplicatePipelineTests
{
    private static ExtractedItem Dinner(string counterparty = "TGI Fridays", string start = "2027-01-15T18:30", string dateText = "Friday 15 January at 6:30pm") =>
        Appointment(title: "Dinner", counterparty: counterparty, start: start, dateText: dateText, location: null);

    /// <summary>An email whose text really contains what the items say, so the validator accepts them.</summary>
    private static MailItem Mail(string id, ExtractedItem[] items)
    {
        var parts = new List<string>();
        if (items.Any(i => i.Kind == ItemKind.Bill)) parts.Add(BillBody);
        foreach (var i in items)
            parts.Add(i.Kind == ItemKind.Bill ? $"Amount due: ${i.Amount:N2}. Invoice {i.Reference}. Please pay by 15/01/2027." : $"Your booking is on {i.SourceDateText}.");
        return Msg(id, body: string.Join(" ", parts), subject: items.Any(i => i.Kind == ItemKind.Bill) ? "Your bill" : "Appointment confirmation", from: "bookings@restaurant.example");
    }

    /// <summary>Runs one message through the pipeline and saves it, like the cycle runner does.</summary>
    private static async Task<MessageCommit> Run(Harness h, string id, bool live, params ExtractedItem[] items)
    {
        h.Next = items;
        var commit = await h.Pipeline.ProcessAsync(Mail(id, items), new PipelineState(dryRun: !live), 0, default);
        foreach (var i in commit.Items.Where(i => i.Extraction.Validation == ValidationStatus.Rejected))
            throw new InvalidOperationException("The test data was rejected: " + string.Join(", ", i.Extraction.Reasons));
        await h.Store.CommitMessageAsync(commit, default);
        return commit;
    }

    private static Harness Make(params (string, string?)[] config) => new(extractor: null, sources: null, configure: null, config);

    [Theory]
    [InlineData(null, SuggestReason.SenderNotVerified, false)]    // a trusted sender with no authentication result: only suggested
    [InlineData(true, SuggestReason.None, true)]                  // verified and trusted: invited
    public async Task The_reason_a_spouse_was_only_suggested_is_saved_with_the_reminder(bool? verified, SuggestReason expectedWhy, bool invited)
    {
        using var h = Make(("Invitees:TrustedSenders:0", "@restaurant.example"));
        var item = Appointment(title: "Dinner", counterparty: "TGI Fridays", start: "2027-01-15T18:30", dateText: "Friday 15 January at 6:30pm",
            location: null, inviteSpouse: true, evidence: "Invite Sam");
        h.Next = [item];
        var mail = Msg("self", body: "Your booking is on Friday 15 January at 6:30pm. Invite Sam.", subject: "Appointment", from: "bookings@restaurant.example")
            with { SenderAuthenticated = verified };

        var commit = await h.Pipeline.ProcessAsync(mail, new PipelineState(dryRun: true), 0, default);

        var reminder = commit.Items.Single().Reminder!;
        reminder.SuggestWhy.ShouldBe(expectedWhy);
        reminder.Attendees.Contains(InviteRole.Spouse).ShouldBe(invited);
    }

    [Fact]
    public async Task A_confirmation_after_a_booking_makes_no_second_event_and_is_labelled_a_repeat()
    {
        using var h = Make();
        var first = await Run(h, "m1", live: true, Dinner());
        var second = await Run(h, "m2", live: true, Dinner(counterparty: "TGI Friday's Gosford", start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm"));

        h.Sink.Created.Count.ShouldBe(1);
        second.Message.Outcome.ShouldBe(MessageOutcome.Written);
        var item = second.Items.Single();
        item.Reminder.ShouldBeNull();   // nothing new to remember: the first one stands for both
        item.Extraction.DuplicateOf.ShouldBe(first.Items.Single().Reminder!.DedupeKey);
        first.Items.Single().Extraction.DuplicateOf.ShouldBeNull();
    }

    [Fact]
    public async Task The_repeat_check_uses_the_configured_window_and_names()
    {
        using var h = Make(("Calendar:DuplicateWindowMinutes", "3"));
        await Run(h, "m1", live: true, Dinner());
        await Run(h, "m2", live: true, Dinner(start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm"));   // 5 minutes later: outside a 3-minute window
        await Run(h, "m3", live: true, Dinner(counterparty: "Smith Physio"));                // another provider at the same time
        h.Sink.Created.Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_morning_and_an_afternoon_visit_to_the_same_provider_stay_separate()
    {
        using var h = Make();
        await Run(h, "m1", live: true, Appointment(counterparty: "Bright Dental", start: "2027-01-15T09:00", dateText: "Friday 15 January at 9:00am"));
        await Run(h, "m2", live: true, Appointment(counterparty: "Bright Dental", start: "2027-01-15T15:00", dateText: "Friday 15 January at 3:00pm"));
        h.Sink.Created.Count.ShouldBe(2);
    }

    [Fact]
    public async Task In_shadow_mode_a_repeat_is_found_too_and_the_calendar_is_never_touched()
    {
        using var h = Make();
        await Run(h, "m1", live: false, Dinner());
        var second = await Run(h, "m2", live: false, Dinner(counterparty: "TGI Fridays Gosford", start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm"));

        second.Items.Single().Reminder.ShouldBeNull();
        second.Items.Single().Extraction.DuplicateOf.ShouldNotBeNull();
        second.Message.Outcome.ShouldBe(MessageOutcome.Shadow);
        h.Sink.Calls.ShouldBeEmpty();
        h.Sink.Lists.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_shadow_row_from_before_going_live_does_not_block_the_event()
    {
        using var h = Make();
        await Run(h, "m1", live: false, Dinner());                                          // shadow period: no event exists
        var live = await Run(h, "m2", live: true, Dinner(counterparty: "TGI Fridays Gosford", start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm"));

        h.Sink.Created.Count.ShouldBe(1);                                                    // so the live one must be written
        live.Items.Single().Reminder!.GraphEventId.ShouldNotBeNull();
        live.Items.Single().Extraction.DuplicateOf.ShouldBeNull();
    }

    [Fact]
    public async Task An_exact_repeat_is_labelled_but_handled_as_before()
    {
        using var h = Make();
        var first = await Run(h, "m1", live: true, Dinner());
        var again = await Run(h, "m2", live: true, Dinner());

        h.Sink.Created.Count.ShouldBe(1);
        again.Items.Single().Reminder!.DedupeKey.ShouldBe(first.Items.Single().Reminder!.DedupeKey);   // the same key, which the store already holds
        again.Items.Single().Extraction.DuplicateOf.ShouldBe(first.Items.Single().Reminder!.DedupeKey);
    }

    [Fact]
    public async Task Two_near_identical_items_in_one_email_make_one_event()
    {
        using var h = Make();
        var c = await Run(h, "m1", live: true, Dinner(), Dinner(counterparty: "TGI Fridays Gosford", start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm"));

        h.Sink.Created.Count.ShouldBe(1);
        c.Items[0].Extraction.DuplicateOf.ShouldBeNull();
        c.Items[1].Extraction.DuplicateOf.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_same_bill_worded_differently_is_one_bill()
    {
        using var h = Make();
        await Run(h, "m1", live: true, Bill());
        var again = await Run(h, "m2", live: true, Bill(counterparty: "Energy Co Pty Ltd"));

        h.Sink.Created.Count.ShouldBe(1);
        again.Items.Single().Reminder.ShouldBeNull();
        again.Items.Single().Extraction.DuplicateOf.ShouldNotBeNull();
    }

    [Fact]
    public async Task Two_different_bills_from_one_company_on_one_day_stay_separate()
    {
        using var h = Make();
        await Run(h, "m1", live: true, Bill(reference: "INV-2027 0042", amount: 1234.50m));
        await Run(h, "m2", live: true, Bill(counterparty: "Energy Co Pty Ltd", reference: "INV-9999", amount: 80m));
        h.Sink.Created.Count.ShouldBe(2);
    }

    // ---- the calendar itself ----
    private const string DinnerInTheCalendar = "Dinner at TGI Fridays";

    [Fact]
    public async Task An_event_already_in_the_calendar_is_not_written_again()
    {
        using var h = Make();
        h.Sink.CalendarEvents.Add(new ExistingEvent("hand-made-1", DinnerInTheCalendar));
        var c = await Run(h, "m1", live: true, Dinner());

        h.Sink.Created.ShouldBeEmpty();
        c.Items.Single().Extraction.DuplicateOf.ShouldBe("calendar");
        c.Items.Single().Reminder.ShouldBeNull();
        // 18:30 Sydney (UTC+11) is 07:30 UTC. The window is 10 minutes either side, and the far end is exclusive.
        h.Sink.Lists.Single().ShouldBe((new DateTimeOffset(2027, 1, 15, 7, 20, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 15, 7, 41, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task The_apps_own_earlier_event_for_this_very_item_is_not_mistaken_for_a_repeat()
    {
        using var h = Make();
        var shadow = await Run(h, "m1", live: false, Dinner());                       // gives us the item's key
        var key = shadow.Items.Single().Reminder!.DedupeKey;
        h.Sink.CalendarEvents.Add(new ExistingEvent("ours", DinnerInTheCalendar, Key: key));   // e.g. written, but the database save failed

        var live = await Run(h, "m2", live: true, Dinner());

        h.Sink.Created.Count.ShouldBe(1);                                              // the normal idempotent write ran
        live.Items.Single().Reminder.ShouldNotBeNull();
        live.Items.Single().Extraction.DuplicateOf.ShouldBeNull();                 // not labelled as a repeat of "calendar": it is our own event
    }

    [Fact]
    public async Task An_event_the_app_made_for_a_different_item_does_count_as_a_repeat()
    {
        using var h = Make();
        h.Sink.CalendarEvents.Add(new ExistingEvent("ours", DinnerInTheCalendar, Key: "some-other-key"));
        var c = await Run(h, "m1", live: true, Dinner());
        h.Sink.Created.ShouldBeEmpty();
        c.Items.Single().Extraction.DuplicateOf.ShouldBe("calendar");
    }

    [Fact]
    public async Task Back_to_back_appointments_for_two_people_stay_separate()
    {
        using var h = Make();
        // the default window is short enough that a 30-minute slot after the first is its own appointment
        var c = await Run(h, "m1", live: true,
            Appointment(counterparty: "Dr Smith", start: "2027-01-15T09:00", dateText: "Friday 15 January at 9:00am", location: null),
            Appointment(counterparty: "Dr Smith", start: "2027-01-15T09:30", dateText: "Friday 15 January at 9:30am", location: null));
        h.Sink.Created.Count.ShouldBe(2);
        c.Items.ShouldAllBe(i => i.Extraction.DuplicateOf == null);
    }

    [Fact]
    public async Task An_event_in_the_calendar_about_something_else_does_not_stop_the_write()
    {
        using var h = Make();
        h.Sink.CalendarEvents.Add(new ExistingEvent("other", "Team meeting"));
        await Run(h, "m1", live: true, Dinner());
        h.Sink.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_calendar_check_can_be_switched_off()
    {
        using var h = Make(("Calendar:CheckCalendarForDuplicates", "false"));
        h.Sink.CalendarEvents.Add(new ExistingEvent("hand-made-1", DinnerInTheCalendar));
        await Run(h, "m1", live: true, Dinner());

        h.Sink.Created.Count.ShouldBe(1);
        h.Sink.Lists.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_calendar_that_cannot_be_read_does_not_stop_the_write()
    {
        using var h = Make();
        h.Sink.ListFails = new HttpRequestException("down");
        var c = await Run(h, "m1", live: true, Dinner());

        h.Sink.Created.Count.ShouldBe(1);
        c.Message.Outcome.ShouldBe(MessageOutcome.Written);
    }

    [Fact]
    public async Task Bills_are_not_looked_for_in_the_calendar()
    {
        using var h = Make();
        h.Sink.CalendarEvents.Add(new ExistingEvent("x", "Energy Co bill"));
        await Run(h, "m1", live: true, Bill());
        h.Sink.Created.Count.ShouldBe(1);
        h.Sink.Lists.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_held_back_item_is_never_treated_as_a_repeat()
    {
        using var h = Make();
        await Run(h, "m1", live: true, Dinner());
        // low confidence: goes to review, not suppressed, and still written (as a review event)
        var c = await Run(h, "m2", live: true, Appointment(title: "Dinner", counterparty: "TGI Fridays", start: "2027-01-15T18:35", dateText: "Friday 15 January at 6:35pm", location: null, confidence: 0.5));
        c.Items.Single().Extraction.DuplicateOf.ShouldBeNull();
        c.Items.Single().Reminder.ShouldNotBeNull();
    }
}
