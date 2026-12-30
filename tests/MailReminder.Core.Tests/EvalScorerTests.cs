namespace MailReminder.Core.Tests;

public class EvalScorerTests
{
    private static ExpectedItem Appt(string start, bool spouse = false, string? end = null, string? loc = null, ValidationStatus? validation = null) =>
        new(ItemKind.Appointment, null, start, end, null, null, loc, spouse, validation, null);

    private static ExpectedItem Bill(string due, decimal? amount = null, string? reference = null) =>
        new(ItemKind.Bill, due, null, null, amount, reference, null, false, null, null);

    private static ExpectedFile Exp(string name, params ExpectedItem[] items) => new(name, ExpectedOutcome.Items, null, null, items);

    private static EvaluatedItem Got(ItemKind kind, string? when, ValidationStatus status = ValidationStatus.Accepted,
        bool spouse = false, decimal? amount = null, string? reference = null, string? location = null, string? end = null,
        params InviteRole[] roles) =>
        new(new ExtractedItem(kind, "t", "c", kind == ItemKind.Bill ? when : null, kind == ItemKind.Appointment ? when : null, end, false,
                location, amount, reference, "text", spouse, null, 0.9), status, [], roles);

    private static EvaluatedItem GotAppt(string when, ValidationStatus status = ValidationStatus.Accepted, bool spouse = false, string? location = null, string? end = null, params InviteRole[] roles) =>
        Got(ItemKind.Appointment, when, status, spouse, null, null, location, end, roles);

    private static ActualFile Act(string name, params EvaluatedItem[] items) => new(name, false, items);

    private static SetScore Score(IEnumerable<ExpectedFile> e, IEnumerable<ActualFile> a) => EvalScorer.Score("set", e.ToList(), a.ToList());

    [Fact]
    public void Perfect_extraction_scores_100_percent_with_no_diffs()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30")), Exp("b", Bill("2027-01-20", 50m, "R1"))],
                      [Act("a", GotAppt("2027-01-15T10:30")), Act("b", Got(ItemKind.Bill, "2027-01-20", amount: 50m, reference: "r-1"))]);
        (s.Precision, s.Recall, s.DateExactMatch).ShouldBe((1.0, 1.0, 1.0));
        s.Diffs.ShouldBeEmpty();
        s.ExpectedItems.ShouldBe(2);
    }

    [Fact]
    public void Empty_expectation_and_empty_result_have_no_rates()
    {
        var s = Score([Exp("n")], [Act("n")]);
        (s.Precision, s.Recall, s.DateExactMatch).ShouldBe((null, null, null));
        s.Diffs.ShouldBeEmpty();
    }

    [Fact]
    public void A_missed_item_lowers_recall_and_is_listed()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a")]);
        s.Recall.ShouldBe(0.0);
        s.Diffs.Single().Lines.ShouldBe(["MISSED appointment 2027-01-15T10:30"]);
    }

    [Fact]
    public void An_unexpected_accepted_item_lowers_precision()
    {
        var s = Score([Exp("n")], [Act("n", GotAppt("2027-01-15T10:30"))]);
        s.Precision.ShouldBe(0.0);
        s.Diffs.Single().Lines.ShouldContain("UNEXPECTED accepted appointment 2027-01-15T10:30");
    }

    [Fact]
    public void An_unexpected_review_item_is_listed_but_does_not_hurt_precision()
    {
        var s = Score([Exp("n")], [Act("n", GotAppt("2027-01-15T10:30", ValidationStatus.Review))]);
        s.Precision.ShouldBeNull();
        s.Diffs.Single().Lines.Single().ShouldStartWith("UNEXPECTED review");
    }

    [Fact]
    public void A_wrong_time_is_paired_but_is_not_an_exact_match_and_is_not_correct()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", GotAppt("2027-01-15T10:00"))]);
        (s.Paired, s.PairedExactDate, s.Recalled, s.Accepted, s.CorrectAccepted).ShouldBe((1, 0, 1, 1, 0));
        s.DateExactMatch.ShouldBe(0.0);
        s.Precision.ShouldBe(0.0);
        s.Diffs.Single().Lines.Single().ShouldContain("start expected 2027-01-15T10:30 got 2027-01-15T10:00");
    }

    [Fact]
    public void A_wrong_day_still_pairs_with_the_nearest_item_of_the_same_kind()
    {
        var s = Score([Exp("a", Bill("2027-01-15"))], [Act("a", Got(ItemKind.Bill, "2027-02-15"))]);
        s.Paired.ShouldBe(1);
        s.PairedExactDate.ShouldBe(0);
    }

    [Fact]
    public void Items_of_different_kinds_never_pair()
    {
        var s = Score([Exp("a", Bill("2027-01-15"))], [Act("a", GotAppt("2027-01-15T10:30"))]);
        s.Paired.ShouldBe(0);
        s.Diffs.Single().Lines.Count.ShouldBe(2);
    }

    [Fact]
    public void Pairing_uses_the_nearest_dates_when_there_are_two_items()
    {
        var s = Score([Exp("a", Appt("2027-02-15T09:00"), Appt("2027-02-15T09:30"))],
                      [Act("a", GotAppt("2027-02-15T09:30"), GotAppt("2027-02-15T09:00"))]);
        (s.Paired, s.PairedExactDate, s.CorrectAccepted).ShouldBe((2, 2, 2));
        s.Diffs.ShouldBeEmpty();
    }

    [Fact]
    public void Rejected_items_are_not_counted_anywhere_but_are_tallied()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", GotAppt("2027-01-15T10:30", ValidationStatus.Rejected))]);
        (s.Rejected, s.Accepted, s.Recalled).ShouldBe((1, 0, 0));
        s.Diffs.Single().Lines.ShouldBe(["REJECTED appointment 2027-01-15T10:30 []", "MISSED appointment 2027-01-15T10:30"]);
    }

    [Fact]
    public void Rejected_items_are_listed_with_their_reason_codes()
    {
        var rejected = new EvaluatedItem(GotAppt("2027-01-15T10:30:00").Item, ValidationStatus.Rejected, [ReasonCodes.Shape], []);
        Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", rejected)]).Diffs.Single().Lines
            .ShouldContain("REJECTED appointment 2027-01-15T10:30:00 [SHAPE]");
    }

    [Fact]
    public void Review_items_count_for_recall_but_not_precision()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", GotAppt("2027-01-15T10:30", ValidationStatus.Review))]);
        s.Recall.ShouldBe(1.0);
        s.Precision.ShouldBeNull();
    }

    [Theory]
    [InlineData("end", "2027-01-15T11:30", "2027-01-15T12:00")]
    public void Optional_fields_are_compared_only_when_given(string field, string expected, string got)
    {
        field.ShouldBe("end");
        var s = Score([Exp("a", Appt("2027-01-15T10:30", end: expected))], [Act("a", GotAppt("2027-01-15T10:30", end: got))]);
        s.CorrectAccepted.ShouldBe(0);
        s.Diffs.Single().Lines.Single().ShouldContain("end expected");

        var ok = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", GotAppt("2027-01-15T10:30", end: got, location: "anywhere"))]);
        ok.CorrectAccepted.ShouldBe(1);
    }

    [Fact]
    public void Amount_reference_and_location_are_checked_when_given()
    {
        Score([Exp("a", Bill("2027-01-15", 10m))], [Act("a", Got(ItemKind.Bill, "2027-01-15", amount: 11m))]).CorrectAccepted.ShouldBe(0);
        Score([Exp("a", Bill("2027-01-15", reference: "INV 1"))], [Act("a", Got(ItemKind.Bill, "2027-01-15", reference: "inv-1"))]).CorrectAccepted.ShouldBe(1);
        Score([Exp("a", Bill("2027-01-15", reference: "INV 1"))], [Act("a", Got(ItemKind.Bill, "2027-01-15", reference: "INV 2"))]).CorrectAccepted.ShouldBe(0);
        Score([Exp("a", Appt("2027-01-15T10:30", loc: "12 Example"))], [Act("a", GotAppt("2027-01-15T10:30", location: "Suite 1, 12 EXAMPLE St"))]).CorrectAccepted.ShouldBe(1);
        Score([Exp("a", Appt("2027-01-15T10:30", loc: "12 Example"))], [Act("a", GotAppt("2027-01-15T10:30"))]).CorrectAccepted.ShouldBe(0);
    }

    [Fact]
    public void An_expected_validation_tier_is_enforced_only_when_given()
    {
        var wrong = Score([Exp("a", Appt("2027-01-15T10:30", validation: ValidationStatus.Review))], [Act("a", GotAppt("2027-01-15T10:30"))]);
        wrong.CorrectAccepted.ShouldBe(0);
        wrong.Diffs.Single().Lines.Single().ShouldContain("validation expected review got accepted");

        Score([Exp("a", Appt("2027-01-15T10:30", validation: ValidationStatus.Review))],
              [Act("a", GotAppt("2027-01-15T10:30", ValidationStatus.Review))]).Diffs.ShouldBeEmpty();
    }

    // ---- spouse ----
    [Fact]
    public void Spouse_flagged_when_not_expected_is_a_false_positive()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [Act("a", GotAppt("2027-01-15T10:30", spouse: true))]);
        s.SpouseFalsePositives.ShouldBe(1);
        s.Diffs.Single().Lines.ShouldContain(l => l.StartsWith("SPOUSE FALSE POSITIVE"));
    }

    [Fact]
    public void A_resolved_spouse_invite_when_not_expected_is_a_false_positive()
    {
        var s = Score([Exp("a", Appt("2027-01-16T10:30"))], [Act("a", GotAppt("2027-01-16T10:30", roles: InviteRole.Spouse))]);
        s.SpouseFalsePositives.ShouldBe(1);
    }

    [Fact]
    public void An_unexpected_unpaired_item_that_flags_the_spouse_is_a_false_positive()
    {
        var s = Score([Exp("n")], [Act("n", GotAppt("2027-01-16T10:30", spouse: true))]);
        s.SpouseFalsePositives.ShouldBe(1);
    }

    [Fact]
    public void A_rejected_item_that_flags_the_spouse_is_not_counted_because_nothing_is_written()
    {
        var s = Score([Exp("n")], [Act("n", GotAppt("2027-01-16T10:30", ValidationStatus.Rejected, spouse: true))]);
        s.SpouseFalsePositives.ShouldBe(0);
    }

    [Fact]
    public void Expected_spouse_invite_that_was_flagged_is_not_a_false_positive()
    {
        var s = Score([Exp("a", Appt("2027-01-16T10:30", spouse: true))], [Act("a", GotAppt("2027-01-16T10:30", spouse: true))]);
        (s.SpouseFalsePositives, s.SpouseMisses).ShouldBe((0, 0));
    }

    [Fact]
    public void Expected_spouse_invite_that_was_not_flagged_is_a_miss()
    {
        var s = Score([Exp("a", Appt("2027-01-16T10:30", spouse: true))], [Act("a", GotAppt("2027-01-16T10:30"))]);
        (s.SpouseFalsePositives, s.SpouseMisses).ShouldBe((0, 1));
    }

    // ---- outcomes, errors, not-run ----
    [Fact]
    public void Native_invite_expectation_matches_a_skipped_file()
    {
        var s = Score([new ExpectedFile("i", ExpectedOutcome.SkippedNativeInvite, null, null, [])], [new ActualFile("i", true, [])]);
        s.OutcomeMismatches.ShouldBe(0);
        s.Diffs.ShouldBeEmpty();
    }

    [Fact]
    public void Skipped_file_that_should_have_been_processed_is_a_mismatch_and_its_items_are_missed()
    {
        var s = Score([Exp("i", Appt("2027-01-15T10:30"))], [new ActualFile("i", true, [])]);
        s.OutcomeMismatches.ShouldBe(1);
        s.Recall.ShouldBe(0.0);
    }

    [Fact]
    public void An_unskipped_file_that_should_be_skipped_is_a_mismatch()
    {
        var s = Score([new ExpectedFile("i", ExpectedOutcome.SkippedNativeInvite, null, null, [])], [Act("i")]);
        s.OutcomeMismatches.ShouldBe(1);
    }

    [Fact]
    public void An_error_counts_as_missed_items_and_is_reported()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30"))], [new ActualFile("a", false, [], "boom")]);
        (s.Errors, s.Recall).ShouldBe((1, 0.0));
        s.Diffs.Single().Lines.ShouldContain("ERROR: boom");
    }

    [Fact]
    public void A_file_with_no_result_is_reported_as_not_run() =>
        Score([Exp("a")], []).Diffs.Single().Lines.ShouldBe(["NOT RUN: no result for this file"]);

    [Fact]
    public void File_names_match_case_insensitively() =>
        Score([Exp("A.EML", Appt("2027-01-15T10:30"))], [Act("a.eml", GotAppt("2027-01-15T10:30"))]).Recall.ShouldBe(1.0);

    [Fact]
    public void Rates_combine_across_files()
    {
        var s = Score([Exp("a", Appt("2027-01-15T10:30")), Exp("b", Appt("2027-01-16T10:30")), Exp("c"), Exp("d")],
                      [Act("a", GotAppt("2027-01-15T10:30")), Act("b", GotAppt("2027-01-16T11:30")), Act("c", GotAppt("2027-01-17T10:30")), Act("d")]);
        (s.Accepted, s.CorrectAccepted).ShouldBe((3, 1));
        s.Precision.ShouldBe(1.0 / 3);
        s.Recall.ShouldBe(1.0);
        s.DateExactMatch.ShouldBe(0.5);
        s.Files.ShouldBe(4);
    }
}

public class SourceCutTests
{
    private static MailItem M(string body, params (string Name, string Text)[] atts) =>
        new("a", "t", "m", DateTimeOffset.UnixEpoch, "x@y.example", null, "Subj", body, atts.Select(a => new AttachmentText(a.Name, a.Text)).ToList(), false);

    [Fact]
    public void Within_budget_nothing_is_cut()
    {
        var c = SourceText.Cut(M("body", ("a.pdf", "attach")), 100);
        (c.Body, c.Truncated).ShouldBe(("body", false));
        c.Attachments.Single().Text.ShouldBe("attach");
    }

    [Fact]
    public void Exactly_at_budget_is_not_truncated() =>
        SourceText.Cut(M("12345", ("a.pdf", "abc")), 5 + 1 + 3).Truncated.ShouldBeFalse();

    [Fact]
    public void One_over_budget_is_truncated_and_the_last_character_is_dropped()
    {
        var c = SourceText.Cut(M("12345", ("a.pdf", "abc")), 5 + 1 + 3 - 1);
        c.Truncated.ShouldBeTrue();
        c.Attachments.Single().Text.ShouldBe("ab");
    }

    [Fact]
    public void Body_is_cut_before_attachments_are_considered()
    {
        var c = SourceText.Cut(M("1234567890", ("a.pdf", "abc")), 4);
        (c.Body, c.Truncated).ShouldBe(("1234", true));
        c.Attachments.ShouldBeEmpty();
    }

    [Fact]
    public void An_attachment_with_no_room_for_any_text_is_dropped_not_emitted_empty() =>
        SourceText.Cut(M("12345", ("a.pdf", "abc")), 6).Attachments.ShouldBeEmpty();

    [Fact]
    public void An_attachment_is_dropped_when_not_even_its_separator_fits() =>
        SourceText.Cut(M("12345", ("a.pdf", "abc")), 5).Attachments.ShouldBeEmpty();

    [Fact]
    public void Later_attachments_are_dropped_first()
    {
        var c = SourceText.Cut(M("b", ("1.pdf", "aaaa"), ("2.pdf", "bbbb")), 1 + 1 + 4 + 1 + 2);
        c.Attachments.Select(a => a.Text).ShouldBe(["aaaa", "bb"]);
    }

    [Fact]
    public void Build_matches_the_cut_exactly()
    {
        var mail = M("12345", ("a.pdf", "abcdef"));
        var (text, truncated) = SourceText.Build(mail, 9);
        text.ShouldBe("Subj\n12345\nabc");
        truncated.ShouldBeTrue();
        SourceText.Full(mail).ShouldBe("Subj\n12345\nabcdef");
    }
}
