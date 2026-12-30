using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class ItemValidatorTests
{
    private static ValidationOutcome Run(ExtractedItem item, MailItem? mail = null, params (string, string?)[] cfg) =>
        Validator(cfg).Validate(item, mail ?? Mail());

    private static MailItem ApptMail() => Mail(ApptBody, "Appointment", "reception@dentist.example", "Bright Dental");

    // ---- happy paths ----
    [Fact]
    public void Valid_bill_is_accepted()
    {
        var o = Run(Bill());
        o.Status.ShouldBe(ValidationStatus.Accepted);
        o.Reasons.ShouldBeEmpty();
        o.Item!.DueDate.ShouldBe(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public void Valid_appointment_is_accepted()
    {
        var o = Run(Appointment(), ApptMail());
        o.Status.ShouldBe(ValidationStatus.Accepted);
        o.Item!.Start.ShouldBe(new DateTime(2027, 1, 15, 10, 30, 0));
    }

    // ---- SHAPE ----
    [Fact] public void Shape_bill_without_due_date_is_rejected() => AssertRejected(Run(Bill(due: null)), ReasonCodes.Shape);
    [Fact] public void Shape_bill_with_start_is_rejected() => AssertRejected(Run(Bill() with { Start = "2027-01-15T10:00" }), ReasonCodes.Shape);
    [Fact] public void Shape_appointment_without_start_is_rejected() => AssertRejected(Run(Appointment(start: null), ApptMail()), ReasonCodes.Shape);
    [Fact] public void Shape_appointment_with_due_date_is_rejected() => AssertRejected(Run(Appointment() with { DueDate = "2027-01-15" }, ApptMail()), ReasonCodes.Shape);

    [Theory]
    [InlineData("15/01/2027")]
    [InlineData("2027-1-5")]
    [InlineData("2027-02-30")]
    [InlineData("2027-01-15T10:30")]
    [InlineData("not a date")]
    public void Shape_bad_due_date_format_is_rejected(string due) => AssertRejected(Run(Bill(due: due)), ReasonCodes.Shape);

    [Theory]
    [InlineData("2027-01-15 10:30")]
    [InlineData("2027-01-15")]
    [InlineData("2027-01-15T10:30:00")]
    [InlineData("2027-01-15T25:00")]
    public void Shape_bad_start_format_is_rejected(string start) => AssertRejected(Run(Appointment(start: start), ApptMail()), ReasonCodes.Shape);

    [Fact] public void Shape_end_not_after_start_is_rejected() => AssertRejected(Run(Appointment(end: "2027-01-15T10:00"), ApptMail()), ReasonCodes.Shape);
    [Fact] public void Shape_unparseable_end_is_rejected() => AssertRejected(Run(Appointment(end: "later"), ApptMail()), ReasonCodes.Shape);
    [Fact] public void Shape_valid_end_is_kept() => Run(Appointment(end: "2027-01-15T11:15"), ApptMail()).Item!.End.ShouldBe(new DateTime(2027, 1, 15, 11, 15, 0));

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public void Shape_confidence_outside_0_to_1_is_rejected(double c) => AssertRejected(Run(Bill(confidence: c)), ReasonCodes.Shape);

    [Fact] public void Shape_title_empty_after_sanitising_is_rejected() => AssertRejected(Run(Bill(title: "https://evil.example/pay")), ReasonCodes.Shape);

    [Fact] public void Shape_counterparty_empty_after_sanitising_is_rejected() => AssertRejected(Run(Bill(counterparty: "billing@power.example")), ReasonCodes.Shape);
    [Fact] public void Shape_undefined_kind_is_rejected() => AssertRejected(Run(Bill() with { Kind = (ItemKind)7 }), ReasonCodes.Shape);

    [Theory]
    [InlineData(0)]
    [InlineData(-120.00)]
    public void Shape_non_positive_amount_is_rejected(double amount) => AssertRejected(Run(Bill(amount: (decimal)amount)), ReasonCodes.Shape);

    [Fact] public void Shape_all_day_appointment_must_start_at_midnight() =>
        AssertRejected(Run(Appointment(start: "2027-01-15T14:30", allDay: true), ApptMail()), ReasonCodes.Shape);
    [Fact] public void Shape_all_day_appointment_end_must_be_midnight() =>
        AssertRejected(Run(Appointment(start: "2027-01-15T00:00", end: "2027-01-16T09:00", allDay: true), ApptMail()), ReasonCodes.Shape);
    [Fact] public void Shape_all_day_appointment_at_midnight_is_accepted() =>
        Run(Appointment(start: "2027-01-15T00:00", end: "2027-01-16T00:00", allDay: true), ApptMail()).Status.ShouldBe(ValidationStatus.Accepted);

    // ---- DATE_TEXT_MISSING ----
    [Fact] public void DateText_not_in_source_is_rejected() => AssertRejected(Run(Bill(dateText: "20/02/2027")), ReasonCodes.DateTextMissing);
    [Fact] public void DateText_empty_is_rejected() => AssertRejected(Run(Bill(dateText: "")), ReasonCodes.DateTextMissing);

    [Fact]
    public void DateText_match_ignores_case_and_whitespace()
    {
        var mail = Mail("Please pay by   FRIDAY\n15 january   2027 .");
        var o = Run(Bill(amount: null, reference: null, dateText: "friday 15 January 2027"), mail);
        o.Status.ShouldBe(ValidationStatus.Accepted);
    }

    // ---- DATE_TEXT_MISMATCH ----
    [Fact]
    public void DateText_with_different_day_goes_to_review()
    {
        var mail = Mail("Pay by 16/01/2027 please.");
        var o = Run(Bill(amount: null, reference: null, dateText: "16/01/2027"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void DateText_with_different_month_goes_to_review()
    {
        var mail = Mail("Pay by 15/02/2027 please.");
        Run(Bill(amount: null, reference: null, dateText: "15/02/2027"), mail).Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void DateText_with_a_different_year_goes_to_review()
    {
        var mail = Mail("Pay by 15/01/2025 please.");
        var o = Run(Bill(amount: null, reference: null, dateText: "15/01/2025"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    // Received 9 Dec 2026 (Sydney). "No month" text resolves to the current month, or the next if already past.
    private static MailItem RecvMail(string body) => Mail(body);

    [Fact]
    public void DateText_with_no_month_resolves_to_the_current_month()
    {
        var mail = RecvMail("Couples appointment Wednesday 16th 5pm.");
        var o = Run(Appointment(start: "2026-12-16T17:00", dateText: "Wednesday 16th 5pm"), mail);
        o.Status.ShouldBe(ValidationStatus.Accepted);
    }

    [Fact]
    public void DateText_with_no_month_and_a_date_already_past_resolves_to_next_month()
    {
        // The 5th has already passed on 9 Dec, so "Tuesday 5th" means 5 January 2027 (a Tuesday).
        var mail = RecvMail("Appointment Tuesday 5th 9am.");
        Run(Appointment(start: "2027-01-05T09:00", dateText: "Tuesday 5th 9am"), mail).Status.ShouldBe(ValidationStatus.Accepted);
    }

    [Fact]
    public void DateText_with_no_month_where_the_model_picked_another_month_goes_to_review()
    {
        // 16 Jun 2027 is also a Wednesday, so the weekday check passes and only the month resolution can catch this.
        var mail = RecvMail("Appointment Wednesday 16th 5pm.");
        var o = Run(Appointment(start: "2027-06-16T17:00", dateText: "Wednesday 16th 5pm"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void DateText_with_a_weekday_and_no_month_finds_the_month_where_the_weekday_fits()
    {
        // Received 9 Dec 2026. 15 Dec is a Tuesday, so "Friday 15th" can only mean 15 Jan 2027 (a Friday).
        var mail = RecvMail("Appointment Friday 15th 5pm.");
        Run(Appointment(start: "2027-01-15T17:00", dateText: "Friday 15th 5pm"), mail).Status.ShouldBe(ValidationStatus.Accepted);
    }

    [Fact]
    public void DateText_with_the_wrong_weekday_goes_to_review()
    {
        var mail = RecvMail("Appointment Friday 16th 5pm.");   // 16 Dec 2026 is a Wednesday
        var o = Run(Appointment(start: "2026-12-16T17:00", dateText: "Friday 16th 5pm"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void DateText_with_a_weekday_that_does_not_fit_the_full_date_goes_to_review()
    {
        var mail = Mail("Pay by Saturday 15 January 2027.");   // a Friday
        Run(Bill(amount: null, reference: null, dateText: "Saturday 15 January 2027"), mail).Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void An_all_day_range_written_compactly_is_confirmed_by_its_first_day()
    {
        var mail = Mail("Year 6 camp is 18 to 20 January 2027. Students return on the last day.");
        var o = Run(Appointment(start: "2027-01-18T00:00", end: "2027-01-21T00:00", allDay: true, dateText: "18 to 20 January 2027"), mail);
        o.Reasons.ShouldNotContain(ReasonCodes.DateTextMismatch);   // the first day matches
        o.Reasons.ShouldBe([ReasonCodes.AllDayRange]);              // but the end date is for a person to check
        o.Item!.AllDay.ShouldBeTrue();
    }

    [Fact]
    public void A_sender_that_failed_authentication_is_held_for_review_with_its_own_reason_code()
    {
        var o = Run(Bill(), Mail() with { SenderAuthenticated = false });
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldBe([ReasonCodes.SenderAuthFailed]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void A_verified_or_unknown_sender_is_not_held_for_review_on_that_account(bool? authenticated) =>
        Run(Bill(), Mail() with { SenderAuthenticated = authenticated }).Status.ShouldBe(ValidationStatus.Accepted);

    [Fact]
    public void An_all_day_range_goes_to_review_so_a_person_checks_the_end_date()
    {
        var mail = Mail("Year 6 camp is 18 to 20 January 2027.");
        var o = Run(Appointment(start: "2027-01-18T00:00", end: "2027-01-21T00:00", allDay: true, dateText: "18 to 20 January 2027"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.AllDayRange);
    }

    [Fact]
    public void A_single_all_day_event_with_no_end_is_accepted()
    {
        var mail = Mail("Day trip on Saturday 23 January 2027. Meet at the wharf.");
        var o = Run(Appointment(start: "2027-01-23T00:00", end: null, allDay: true, dateText: "Saturday 23 January 2027"), mail);
        o.Status.ShouldBe(ValidationStatus.Accepted);
    }

    [Fact]
    public void A_single_all_day_event_with_an_explicit_end_of_the_next_midnight_is_not_a_range()
    {
        var mail = Mail("Day trip on Saturday 23 January 2027.");
        var o = Run(Appointment(start: "2027-01-23T00:00", end: "2027-01-24T00:00", allDay: true, dateText: "Saturday 23 January 2027"), mail);
        o.Status.ShouldBe(ValidationStatus.Accepted);
    }

    [Fact]
    public void A_two_day_all_day_event_is_a_range()
    {
        var mail = Mail("Camp on 23 and 24 January 2027.");
        Run(Appointment(start: "2027-01-23T00:00", end: "2027-01-25T00:00", allDay: true, dateText: "23 and 24 January 2027"), mail)
            .Reasons.ShouldContain(ReasonCodes.AllDayRange);
    }

    [Fact]
    public void A_timed_appointment_with_an_end_is_not_treated_as_a_range()
    {
        var mail = Mail("Appointment Friday 15 January 2027 10:30am to 11:15am");
        var o = Run(Appointment(start: "2027-01-15T10:30", end: "2027-01-15T11:15", dateText: "Friday 15 January 2027"), mail);
        o.Reasons.ShouldNotContain(ReasonCodes.AllDayRange);
    }

    [Fact]
    public void DateText_that_cannot_be_parsed_goes_to_review()
    {
        var mail = Mail("Pay by the end of next week.");
        var o = Run(Bill(amount: null, reference: null, dateText: "the end of next week"), mail);
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateTextMismatch);
    }

    [Fact]
    public void DateText_matching_day_and_month_passes()
    {
        var mail = Mail("Pay by 15 Jan.");
        Run(Bill(amount: null, reference: null, dateText: "15 Jan"), mail).Status.ShouldBe(ValidationStatus.Accepted);
    }

    // ---- DATE_RANGE ----
    private static ValidationOutcome RunOn(DateOnly date)
    {
        var text = date.ToString("dd/MM/yyyy");
        return Run(Bill(due: date.ToString("yyyy-MM-dd"), amount: null, reference: null, dateText: text), Mail($"Pay by {text}."));
    }

    [Fact] public void Range_exactly_7_days_past_is_accepted() => RunOn(new DateOnly(2026, 12, 3)).Status.ShouldBe(ValidationStatus.Accepted);
    [Fact]
    public void Range_8_days_past_goes_to_review()
    {
        var o = RunOn(new DateOnly(2026, 12, 2));
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.DateRange);
    }
    [Fact] public void Range_exactly_18_months_ahead_is_accepted() => RunOn(new DateOnly(2028, 6, 10)).Status.ShouldBe(ValidationStatus.Accepted);
    [Fact] public void Range_beyond_18_months_is_rejected() => AssertRejected(RunOn(new DateOnly(2028, 6, 11)), ReasonCodes.DateRange);
    [Fact] public void Range_today_is_accepted() => RunOn(new DateOnly(2026, 12, 10)).Status.ShouldBe(ValidationStatus.Accepted);

    // ---- AMOUNT_MISSING ----
    [Theory]
    [InlineData("Total 123.45 due", 123.45)]
    [InlineData("Total $123.45 due", 123.45)]
    [InlineData("Total $1,234.50 due", 1234.50)]
    [InlineData("Total 1234.50 due", 1234.50)]
    [InlineData("Total $50 due", 50)]
    [InlineData("Total $1,000 due", 1000)]
    [InlineData("Amount: $123.45.", 123.45)]
    public void Amount_common_forms_are_found(string text, decimal amount)
    {
        var o = Run(Bill(amount: amount, reference: null), Mail(text + " 15/01/2027"));
        o.Reasons.ShouldNotContain(ReasonCodes.AmountMissing);
    }

    [Theory]
    [InlineData("Total $223.45 due", 123.45)]
    [InlineData("Total $1123.45 due", 123.45)]
    [InlineData("Total $123.456 due", 123.45)]
    [InlineData("Total $1,234.50 due", 234.50)]
    [InlineData("No money here", 10)]
    public void Amount_absent_goes_to_review(string text, decimal amount)
    {
        var o = Run(Bill(amount: amount, reference: null), Mail(text + " 15/01/2027"));
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.AmountMissing);
    }

    [Fact] public void Amount_null_skips_the_check() => Run(Bill(amount: null, reference: null), Mail("15/01/2027")).Status.ShouldBe(ValidationStatus.Accepted);

    // ---- REF_MISSING ----
    [Fact] public void Reference_found_ignoring_spaces() => Run(Bill(reference: "INV-20270042")).Reasons.ShouldNotContain(ReasonCodes.RefMissing);
    [Fact] public void Reference_found_ignoring_case() => Run(Bill(reference: "inv-2027 0042")).Reasons.ShouldNotContain(ReasonCodes.RefMissing);

    [Fact]
    public void Reference_absent_goes_to_review()
    {
        var o = Run(Bill(reference: "INV-9999"));
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.RefMissing);
    }

    [Fact] public void Reference_null_skips_the_check() => Run(Bill(reference: null)).Reasons.ShouldNotContain(ReasonCodes.RefMissing);

    // ---- TRUNCATED ----
    [Fact]
    public void Truncated_input_goes_to_review()
    {
        var mail = Mail("Pay by 15/01/2027. " + new string('x', 300));
        var o = Run(Bill(amount: null, reference: null), mail, ("Ollama:MaxInputChars", "100"));
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldContain(ReasonCodes.Truncated);
    }

    [Fact]
    public void Truncated_input_hides_text_beyond_the_cut()
    {
        var mail = Mail(new string('x', 300) + " Pay by 15/01/2027.");
        AssertRejected(Run(Bill(amount: null, reference: null), mail, ("Ollama:MaxInputChars", "100")), ReasonCodes.DateTextMissing);
    }

    [Fact] public void Input_exactly_at_the_budget_is_not_truncated()
    {
        var body = "Pay by 15/01/2027.";
        Run(Bill(amount: null, reference: null), Mail(body), ("Ollama:MaxInputChars", body.Length.ToString())).Reasons.ShouldNotContain(ReasonCodes.Truncated);
    }

    // ---- confidence ----
    [Theory]
    [InlineData(0.39, ValidationStatus.Rejected, ReasonCodes.LowConfidence)]
    [InlineData(0.40, ValidationStatus.Review, ReasonCodes.MidConfidence)]
    [InlineData(0.69, ValidationStatus.Review, ReasonCodes.MidConfidence)]
    [InlineData(0.70, ValidationStatus.Accepted, null)]
    [InlineData(1.0, ValidationStatus.Accepted, null)]
    public void Confidence_thresholds(double c, ValidationStatus status, string? code)
    {
        var o = Run(Bill(confidence: c));
        o.Status.ShouldBe(status);
        if (code is null) o.Reasons.ShouldBeEmpty(); else o.Reasons.ShouldContain(code);
    }

    [Fact] public void Low_confidence_does_not_also_report_mid() => Run(Bill(confidence: 0.1)).Reasons.ShouldNotContain(ReasonCodes.MidConfidence);

    // ---- precedence and reasons ----
    [Fact]
    public void Worst_outcome_wins_and_all_reasons_are_reported()
    {
        var o = Run(Bill(amount: 5m, reference: "NOPE", confidence: 0.5));
        o.Status.ShouldBe(ValidationStatus.Review);
        o.Reasons.ShouldBe([ReasonCodes.AmountMissing, ReasonCodes.RefMissing, ReasonCodes.MidConfidence], ignoreOrder: true);

        var r = Run(Bill(amount: 5m, confidence: 0.1));
        r.Status.ShouldBe(ValidationStatus.Rejected);
        r.Reasons.ShouldContain(ReasonCodes.AmountMissing);
        r.Reasons.ShouldContain(ReasonCodes.LowConfidence);
        r.Item.ShouldBeNull();
    }

    [Fact]
    public void Review_outcome_carries_item_status_and_reasons()
    {
        var o = Run(Bill(reference: "NOPE"));
        o.Item!.Status.ShouldBe(ValidationStatus.Review);
        o.Item.Reasons.ShouldBe([ReasonCodes.RefMissing]);
    }

    // ---- SANITISE ----
    [Fact]
    public void Sanitise_cleans_title_location_and_counterparty_and_never_fails()
    {
        var item = Appointment(title: "Dentist <b>visit</b> see https://evil.example/x", counterparty: "Bright Dental www.evil.example",
            location: "12 Example St\u0007 mail me@evil.example");
        var o = Run(item, ApptMail());
        o.Status.ShouldBe(ValidationStatus.Accepted);
        o.Item!.Title.ShouldBe("Dentist visit see");
        o.Item.Counterparty.ShouldBe("Bright Dental");
        o.Item.Location.ShouldBe("12 Example St mail");
    }

    [Fact]
    public void Sanitise_caps_lengths_at_120_80_and_200()
    {
        var item = Appointment(title: new string('a', 500), counterparty: new string('b', 500), location: new string('c', 500));
        var v = Run(item, ApptMail()).Item!;
        v.Title.Length.ShouldBe(120);
        v.Counterparty.Length.ShouldBe(80);
        v.Location!.Length.ShouldBe(200);
    }

    private static void AssertRejected(ValidationOutcome o, string code)
    {
        o.Status.ShouldBe(ValidationStatus.Rejected);
        o.Reasons.ShouldContain(code);
        o.Item.ShouldBeNull();
    }
}
