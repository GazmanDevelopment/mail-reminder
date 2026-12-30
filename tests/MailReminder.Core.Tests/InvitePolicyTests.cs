using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class InvitePolicyTests
{
    // Saturday 16 Jan 2027: not a working day, so only the spouse rule can fire.
    private static readonly DateTime Saturday = new(2027, 1, 16, 10, 30, 0);
    // Friday 15 Jan 2027.
    private static readonly DateTime Friday = new(2027, 1, 15, 10, 30, 0);

    private const string Evidence = "your partner Sam";
    private const string Body = "Your appointment is booked. Please bring your partner Sam along.";

    private static MailItem From(string address, string? name = "Bright Dental", string body = Body) =>
        Mail(body, "Appointment", address, name);

    private static ValidatedItem Spouse(ValidationStatus status = ValidationStatus.Accepted, bool invite = true,
        string? evidence = "partner Sam", DateTime? when = null) =>
        ValidAppt(when ?? Saturday, null, invite, evidence, status);

    private static InviteRole[] Roles(IReadOnlyList<Attendee> a) => a.Select(x => x.Role).ToArray();

    // ---- spouse truth table ----
    [Fact]
    public void Spouse_is_invited_when_all_five_conditions_hold() =>
        Roles(Policy().Resolve(Spouse(), From("reception@dentist.example"))).ShouldBe([InviteRole.Spouse]);

    [Theory]
    [InlineData(ValidationStatus.Review)]
    [InlineData(ValidationStatus.Rejected)]
    public void Spouse_condition_1_item_must_be_accepted(ValidationStatus status)
    {
        var d = Policy().Decide(Spouse(status), From("reception@dentist.example"));
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeFalse();
    }

    [Fact]
    public void Spouse_condition_2_invite_spouse_must_be_true() =>
        Policy().Resolve(Spouse(invite: false), From("reception@dentist.example")).ShouldBeEmpty();

    [Theory]
    [InlineData("my wife")]
    [InlineData(null)]
    [InlineData("")]
    public void Spouse_condition_3_evidence_must_appear_in_source(string? evidence) =>
        Policy().Resolve(Spouse(evidence: evidence), From("reception@dentist.example")).ShouldBeEmpty();

    [Fact]
    public void Spouse_condition_3_evidence_match_ignores_case_and_whitespace() =>
        Roles(Policy().Resolve(Spouse(evidence: "PARTNER\n  sam"), From("reception@dentist.example"))).ShouldBe([InviteRole.Spouse]);

    [Fact]
    public void Spouse_condition_4_untrusted_sender_gets_no_invite_but_a_suggestion()
    {
        var d = Policy().Decide(Spouse(), From("noreply@unknown.example"));
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeTrue();
    }

    [Fact]
    public void Spouse_condition_5_kind_must_be_allowed()
    {
        var p = Policy(("Invitees:Spouse:AllowedKinds:0", "bill"));   // now [bill, bill]
        var d = p.Decide(Spouse(), From("reception@dentist.example"));
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeFalse();
    }

    [Fact]
    public void Spouse_can_be_invited_to_a_bill_when_bills_are_allowed()
    {
        var bill = ValidBill() with { InviteSpouse = true, InviteEvidence = "partner Sam" };
        Roles(Policy().Resolve(bill, From("reception@dentist.example"))).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void Spouse_is_never_invited_without_a_configured_address() =>
        Policy(("Invitees:Spouse:Email", ""), ("Invitees:Spouse:Enabled", "false")).Resolve(Spouse(), From("reception@dentist.example")).ShouldBeEmpty();

    // ---- trusted sender: address only ----
    [Theory]
    [InlineData("attacker@evil.example", "reception@dentist.example")]     // display name impersonates a trusted address
    [InlineData("attacker@evil.example", "Bright Dental <reception@dentist.example>")]
    public void Trusted_sender_check_ignores_display_name(string address, string displayName) =>
        Policy().Resolve(Spouse(), From(address, displayName)).ShouldBeEmpty();

    [Theory]
    [InlineData("x@dentist.example.evil.com")]
    [InlineData("x@evildentist.example")]
    [InlineData("x@evil-dentist.example")]
    [InlineData("x@mail.dentist.example")]                 // subdomains are not trusted unless listed
    [InlineData("dentist.example")]
    [InlineData("x@@dentist.example")]
    [InlineData("a@evil.example, b@dentist.example")]
    [InlineData("Bright <x@dentist.example>")]
    [InlineData("")]
    public void Lookalike_and_malformed_senders_are_not_trusted(string address) =>
        Policy().Resolve(Spouse(), From(address)).ShouldBeEmpty();

    [Theory]
    [InlineData("x@dentist.example")]
    [InlineData("X@DENTIST.EXAMPLE")]
    [InlineData("x@gpclinic.example")]
    public void Domain_entries_match_the_exact_domain_case_insensitively(string address) =>
        Roles(Policy().Resolve(Spouse(), From(address))).ShouldBe([InviteRole.Spouse]);

    [Fact]
    public void Full_address_entries_match_only_that_address()
    {
        var p = Policy(("Invitees:TrustedSenders:2", "exact@school.example"));
        Roles(p.Resolve(Spouse(), From("exact@school.example"))).ShouldBe([InviteRole.Spouse]);
        p.Resolve(Spouse(), From("other@school.example")).ShouldBeEmpty();
    }

    // ---- always-invite senders (a config rule: no model involvement) ----
    private static InvitePolicy Always(params string[] senders) =>
        Policy(senders.Select((s, i) => ($"Invitees:Spouse:AlwaysInviteSenders:{i}", (string?)s)).ToArray());

    [Fact]
    public void Always_invite_sender_gets_the_spouse_on_a_bill_with_no_mention_in_the_email()
    {
        var bill = ValidBill();   // invite_spouse false, no evidence
        Roles(Always("@card.example").Resolve(bill, From("statements@card.example", body: "Your statement is ready."))).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void Always_invite_does_not_depend_on_the_trusted_sender_list()
    {
        // card.example is not in TrustedSenders; the always-invite list is itself the trust decision.
        Policy().Resolve(ValidBill(), From("statements@card.example")).ShouldBeEmpty();
        Roles(Always("@card.example").Resolve(ValidBill(), From("statements@card.example"))).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void Always_invite_applies_to_a_full_address_entry_only_for_that_address()
    {
        var p = Always("billing@card.example");
        Roles(p.Resolve(ValidBill(), From("billing@card.example"))).ShouldBe([InviteRole.Spouse]);
        p.Resolve(ValidBill(), From("other@card.example")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("x@card.example.evil.com")]
    [InlineData("x@evilcard.example")]
    [InlineData("x@mail.card.example")]
    [InlineData("Card <x@card.example>")]
    public void Always_invite_is_not_fooled_by_lookalike_senders_or_display_names(string address) =>
        Always("@card.example").Resolve(ValidBill(), From(address)).ShouldBeEmpty();

    [Theory]
    [InlineData(ValidationStatus.Review)]
    [InlineData(ValidationStatus.Rejected)]
    public void Always_invite_still_requires_an_accepted_item(ValidationStatus status) =>
        Always("@card.example").Resolve(ValidBill(status: status), From("x@card.example")).ShouldBeEmpty();

    [Fact]
    public void Always_invite_still_respects_the_allowed_kinds()
    {
        var p = Policy(("Invitees:Spouse:AllowedKinds:0", "appointment"), ("Invitees:Spouse:AllowedKinds:1", "appointment"), ("Invitees:Spouse:AlwaysInviteSenders:0", "@card.example"));
        p.Resolve(ValidBill(), From("x@card.example")).ShouldBeEmpty();
    }

    [Fact]
    public void Always_invite_needs_a_configured_spouse_address() =>
        Policy(("Invitees:Spouse:Email", ""), ("Invitees:Spouse:Enabled", "false"), ("Invitees:Spouse:AlwaysInviteSenders:0", "@card.example"))
            .Resolve(ValidBill(), From("x@card.example")).ShouldBeEmpty();

    [Fact]
    public void Always_invite_adds_the_spouse_once_even_when_the_text_also_asks_for_it()
    {
        var bill = ValidBill() with { InviteSpouse = true, InviteEvidence = "partner Sam" };
        Roles(Always("@dentist.example").Resolve(bill, From("reception@dentist.example"))).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void Always_invite_never_adds_the_work_account_to_a_bill() =>
        Roles(Always("@card.example").Resolve(ValidBill(), From("x@card.example"))).ShouldNotContain(InviteRole.Work);

    [Fact]
    public void A_sender_that_failed_authentication_gets_no_spouse_invite_by_either_route()
    {
        var spoofed = From("billing@card.example") with { SenderAuthenticated = false };
        Always("@card.example").Resolve(ValidBill(), spoofed).ShouldBeEmpty();

        var textRoute = From("reception@dentist.example") with { SenderAuthenticated = false };
        var d = Policy().Decide(Spouse(), textRoute);
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeFalse();
    }

    // ---- the sender must be verified (phase 6) ----

    [Fact]
    public void A_sender_whose_dmarc_passed_is_invited_as_normal()
    {
        var mail = From("billing@card.example") with { SenderAuthenticated = true };
        Roles(Always("@card.example").Resolve(ValidBill(), mail)).ShouldBe([InviteRole.Spouse]);
    }

    [Fact]
    public void An_unverified_sender_gets_a_suggestion_not_an_invite_on_the_always_invite_route()
    {
        var mail = From("billing@card.example") with { SenderAuthenticated = null };
        var d = Always("@card.example").Decide(ValidBill(), mail);
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeTrue();
    }

    [Fact]
    public void An_unverified_sender_gets_a_suggestion_not_an_invite_on_the_text_route_even_if_trusted()
    {
        var d = Policy().Decide(Spouse(), From("reception@dentist.example") with { SenderAuthenticated = null });
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeTrue();
    }

    [Fact]
    public void A_stranger_cannot_put_an_event_on_the_work_calendar_even_with_a_valid_dmarc()
    {
        // An attacker's own domain passes its own DMARC, so verification alone is not enough for the work calendar.
        var stranger = From("anyone@attacker.example") with { SenderAuthenticated = true };
        Policy().Resolve(ValidAppt(Friday), stranger).ShouldBeEmpty();
        Roles(Policy().Resolve(ValidAppt(Friday), From("x@dentist.example"))).ShouldBe([InviteRole.Work]);   // a trusted sender still works
    }

    [Fact]
    public void Work_trust_can_be_relaxed_in_configuration_but_verification_still_applies()
    {
        var relaxed = Policy(("Invitees:Work:TrustedSendersOnly", "false"));
        var stranger = From("anyone@attacker.example") with { SenderAuthenticated = true };
        Roles(relaxed.Resolve(ValidAppt(Friday), stranger)).ShouldBe([InviteRole.Work]);
        relaxed.Resolve(ValidAppt(Friday), stranger with { SenderAuthenticated = null }).ShouldBeEmpty();
        relaxed.Resolve(ValidAppt(Friday), stranger with { SenderAuthenticated = false }).ShouldBeEmpty();
    }

    [Fact]
    public void Work_senders_are_matched_by_address_never_by_display_name_or_a_lookalike_domain()
    {
        Policy().Resolve(ValidAppt(Friday), From("attacker@evil.example", "reception@dentist.example")).ShouldBeEmpty();
        Policy().Resolve(ValidAppt(Friday), From("reception@dentist.example.evil.com")).ShouldBeEmpty();
        Policy().Resolve(ValidAppt(Friday), From("reception@evildentist.example")).ShouldBeEmpty();
    }

    [Fact]
    public void An_unverified_sender_never_invites_work()
    {
        var d = Policy().Decide(ValidAppt(Friday), From("x@dentist.example") with { SenderAuthenticated = null });
        d.Attendees.ShouldBeEmpty();
    }

    [Fact]
    public void A_failed_sender_gets_nothing_at_all_not_even_a_suggestion()
    {
        var failed = From("reception@dentist.example") with { SenderAuthenticated = false };
        var spouse = Policy().Decide(Spouse(), failed);
        (spouse.Attendees.Count, spouse.SuggestSpouse).ShouldBe((0, false));
        var work = Policy().Decide(ValidAppt(Friday), failed);
        (work.Attendees.Count, work.SuggestSpouse).ShouldBe((0, false));
        var always = Always("@card.example").Decide(ValidBill(), From("billing@card.example") with { SenderAuthenticated = false });
        (always.Attendees.Count, always.SuggestSpouse).ShouldBe((0, false));
    }

    [Fact]
    public void Turning_the_requirement_off_lets_unknown_results_through_but_never_a_failure()
    {
        var lax = ("Invitees:RequireAuthenticatedSender", "false");
        var unknown = From("reception@dentist.example") with { SenderAuthenticated = null };
        Roles(Policy(lax).Resolve(Spouse(), unknown)).ShouldBe([InviteRole.Spouse]);
        Policy(lax).Resolve(Spouse(), unknown with { SenderAuthenticated = false }).ShouldBeEmpty();
    }

    // ---- work ----
    [Fact]
    public void Work_is_invited_to_an_appointment_in_working_hours() =>
        Roles(Policy().Resolve(ValidAppt(Friday), From("x@dentist.example"))).ShouldBe([InviteRole.Work]);

    [Fact]
    public void Work_is_never_invited_to_a_bill() =>
        Policy().Resolve(ValidBill(due: new DateOnly(2027, 1, 15)), From("x@dentist.example")).ShouldBeEmpty();

    [Fact]
    public void Work_is_never_invited_to_a_bill_even_with_spouse_evidence()
    {
        var bill = ValidBill() with { InviteSpouse = true, InviteEvidence = "partner Sam" };
        Roles(Policy().Resolve(bill, From("reception@dentist.example"))).ShouldNotContain(InviteRole.Work);
    }

    [Fact] public void Work_is_not_invited_on_a_weekend() => Policy().Resolve(ValidAppt(Saturday), From("x@dentist.example")).ShouldBeEmpty();

    [Theory]
    [InlineData("15", "2027-01-15T07:45", false)]                 // 07:45 + 15 = 08:00 exactly: not inside hours
    [InlineData("30", "2027-01-15T07:45", true)]
    [InlineData("60", "2027-01-15T07:15", true)]                  // 07:15 + 60 = 08:15
    [InlineData("30", "2027-01-15T07:15", false)]
    public void The_invite_policy_uses_the_configured_default_length(string minutes, string start, bool expected) =>
        Policy(("Calendar:DefaultAppointmentMinutes", minutes)).Resolve(ValidAppt(DateTime.Parse(start)), From("x@dentist.example"))
            .Any(a => a.Role == InviteRole.Work).ShouldBe(expected);

    [Theory]
    [InlineData("2027-01-15T06:00", "2027-01-15T07:30", false)]   // wholly before
    [InlineData("2027-01-15T07:30", "2027-01-15T08:00", false)]   // ends exactly at start of hours
    [InlineData("2027-01-15T07:30", "2027-01-15T08:30", true)]    // straddles the start
    [InlineData("2027-01-15T08:00", "2027-01-15T09:00", true)]
    [InlineData("2027-01-15T17:00", "2027-01-15T18:00", true)]    // straddles the end
    [InlineData("2027-01-15T17:30", "2027-01-15T18:30", false)]   // starts exactly at end of hours
    [InlineData("2027-01-15T18:00", "2027-01-15T19:00", false)]   // wholly after
    [InlineData("2027-01-15T12:00", null, true)]                  // no end: 30 minutes assumed
    [InlineData("2027-01-15T17:00", null, true)]
    [InlineData("2027-01-15T17:45", null, false)]
    [InlineData("2027-01-15T07:15", null, false)]                 // 07:15 + 30 = 07:45: still before hours (60 minutes would reach 08:15)
    [InlineData("2027-01-15T07:45", null, true)]                  // 07:45 + 30 = 08:15: reaches the start of hours
    [InlineData("2027-01-16T10:00", "2027-01-18T10:00", true)]    // Sat to Mon: reaches Monday hours
    public void Work_invite_follows_working_hours(string start, string? end, bool expected)
    {
        var item = ValidAppt(DateTime.Parse(start), end is null ? null : DateTime.Parse(end));
        Policy().Resolve(item, From("x@dentist.example")).Any(a => a.Role == InviteRole.Work).ShouldBe(expected);
    }

    [Fact]
    public void Work_is_invited_to_an_all_day_appointment_on_a_working_day() =>
        Roles(Policy().Resolve(ValidAppt(new DateTime(2027, 1, 15), null, allDay: true), From("x@dentist.example"))).ShouldBe([InviteRole.Work]);

    [Theory]
    [InlineData(ValidationStatus.Review)]
    [InlineData(ValidationStatus.Rejected)]
    public void Work_requires_an_accepted_item(ValidationStatus status) =>
        Policy().Resolve(ValidAppt(Friday, status: status), From("x@dentist.example")).ShouldBeEmpty();

    [Fact]
    public void Work_is_not_invited_without_a_configured_address() =>
        Policy(("Invitees:Work:Email", ""), ("Invitees:Work:Enabled", "false")).Resolve(ValidAppt(Friday), From("x@dentist.example")).ShouldBeEmpty();

    [Fact]
    public void Work_respects_configured_working_days()
    {
        var p = Policy(("Invitees:Work:WorkingHours:Days:4", "Sat"));
        Roles(p.Resolve(ValidAppt(Saturday), From("x@dentist.example"))).ShouldBe([InviteRole.Work]);
    }

    [Fact]
    public void Spouse_and_work_can_both_be_invited()
    {
        var item = ValidAppt(Friday, null, true, "partner Sam");
        Roles(Policy().Resolve(item, From("reception@dentist.example"))).ShouldBe([InviteRole.Spouse, InviteRole.Work], ignoreOrder: true);
    }

    [Fact]
    public void Attendees_carry_a_role_and_nothing_that_could_hold_an_address() =>
        typeof(Attendee).GetProperties().Select(p => p.Name).ShouldBe(["Role"]);

    [Fact]
    public void Evidence_const_is_in_the_test_body() => Body.ShouldContain("partner Sam");
}

public class InviteExplanationTests
{
    private const string Body = "Your appointment is booked. Please bring your partner Sam along.";
    private static readonly DateTime Saturday = new(2027, 1, 16, 10, 30, 0);   // not a working day, so work has its own reason

    private static MailItem From(string address, bool? verified = true) => Mail(Body, "Appointment", address, "Bright Dental") with { SenderAuthenticated = verified };
    private static ValidatedItem Item(bool invite = true, string? evidence = "partner Sam") => ValidAppt(Saturday, null, invite, evidence, ValidationStatus.Accepted);
    private static string[] Why(InviteDecision d) => [.. d.Reasons];

    [Fact]
    public void An_unverified_sender_that_is_trusted_is_suggested_with_the_reason_not_verified()
    {
        var d = Policy().Decide(Item(), From("reception@dentist.example", verified: null));
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeTrue();
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotVerified);
        Why(d).ShouldContain(w => w.StartsWith("Spouse:") && w.Contains("authentication result is unknown"));
    }

    [Fact]
    public void An_untrusted_but_verified_sender_is_suggested_with_the_reason_not_trusted()
    {
        var d = Policy().Decide(Item(), From("noreply@unknown.example"));
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotTrusted);
        Why(d).ShouldContain(w => w.Contains("not on Invitees.TrustedSenders"));
    }

    private const string Me = "me@dentist.example";   // a trusted sender (its domain is on the sample's TrustedSenders)

    [Fact]
    public void An_exempt_address_with_an_unknown_result_counts_as_verified_and_the_spouse_is_invited()
    {
        var d = Policy(("Invitees:AuthExemptSenders:0", Me)).Decide(Item(), From(Me, verified: null));
        d.Attendees.Select(a => a.Role).ShouldBe([InviteRole.Spouse]);
        d.SuggestSpouse.ShouldBeFalse();
    }

    [Fact]
    public void The_same_unknown_result_from_the_same_domain_but_another_address_is_still_only_a_suggestion()
    {
        var d = Policy(("Invitees:AuthExemptSenders:0", Me)).Decide(Item(), From("someone.else@dentist.example", verified: null));
        d.Attendees.ShouldBeEmpty();
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotVerified);
    }

    [Fact]
    public void An_exempt_address_is_matched_exactly_ignoring_case_and_never_as_a_domain()
    {
        var p = Policy(("Invitees:AuthExemptSenders:0", "ME@Dentist.Example"));
        p.Decide(Item(), From("Me@dentist.example", verified: null)).Attendees.ShouldNotBeEmpty();
        SenderTrust.IsExactAddress("anyone@dentist.example", ["@dentist.example"]).ShouldBeFalse();   // a domain entry never matches here
        SenderTrust.IsExactAddress(null, [Me]).ShouldBeFalse();
        SenderTrust.IsExactAddress("", [Me]).ShouldBeFalse();
        SenderTrust.IsExactAddress("a@b.example, " + Me, [Me]).ShouldBeFalse();
    }

    [Fact]
    public void A_failed_check_is_refused_even_for_an_exempt_address()
    {
        var d = Policy(("Invitees:AuthExemptSenders:0", Me)).Decide(Item(), From(Me, verified: false));
        d.Attendees.ShouldBeEmpty();
        d.SuggestSpouse.ShouldBeFalse();
        Why(d).ShouldContain(w => w.Contains("FAILED"));
    }

    [Fact]
    public void Exemption_removes_only_the_authentication_check_so_an_untrusted_exempt_address_is_still_not_trusted()
    {
        // Built directly: the options validator would stop the real app from starting with this list.
        var options = new InviteesOptions
        {
            Spouse = new SpouseInviteeOptions { Enabled = true, Email = "partner@example.com", AllowedKinds = ["appointment"] },
            AuthExemptSenders = ["noreply@unknown.example"],
        };
        var policy = new InvitePolicy(Microsoft.Extensions.Options.Options.Create(options), Microsoft.Extensions.Options.Options.Create(new CalendarOptions()));
        var d = policy.Decide(Item(), From("noreply@unknown.example", verified: null));
        d.Attendees.ShouldBeEmpty();
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotTrusted);   // not "not verified": the check was waived, the trust was not
    }

    [Fact]
    public void Exemption_also_lets_the_work_invite_through_for_an_unknown_result()
    {
        var friday = ValidAppt(new DateTime(2027, 1, 15, 10, 30, 0), null, false, null, ValidationStatus.Accepted);
        var p = Policy(("Invitees:AuthExemptSenders:0", Me));
        p.Decide(friday, From(Me, verified: null)).Attendees.Select(a => a.Role).ShouldBe([InviteRole.Work]);
        Policy().Decide(friday, From(Me, verified: null)).Attendees.ShouldBeEmpty();   // without the exemption, no
    }

    [Theory]
    [InlineData(null, true)]     // unknown + exempt: the exemption is what let the invite through
    [InlineData(true, false)]    // already verified: the exemption did not matter
    public void The_decision_says_when_the_exemption_was_what_let_an_invite_through(bool? verified, bool used)
    {
        var d = Policy(("Invitees:AuthExemptSenders:0", Me)).Decide(Item(), From(Me, verified));
        d.Attendees.ShouldNotBeEmpty();
        d.UsedAuthExemption.ShouldBe(used);
    }

    [Fact]
    public void Nothing_is_flagged_when_no_one_was_invited_or_the_sender_is_not_exempt()
    {
        Policy().Decide(Item(), From(Me, verified: null)).UsedAuthExemption.ShouldBeFalse();
        Policy(("Invitees:AuthExemptSenders:0", Me)).Decide(Item(invite: false), From(Me, verified: null)).UsedAuthExemption.ShouldBeFalse();
    }

    [Fact]
    public void A_blank_or_missing_exempt_entry_is_a_validation_error_not_a_crash()
    {
        foreach (var entry in new string?[] { null, "", "   " })
        {
            var o = new InviteesOptions { AuthExemptSenders = [entry!] };
            var errors = o.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(o)).ToList();
            errors.ShouldContain(e => e.ErrorMessage!.Contains("AuthExemptSenders"));
        }
    }

    [Fact]
    public void The_reason_text_points_at_the_setting_for_an_unknown_result()
    {
        var d = Policy().Decide(Item(), From(Me, verified: null));
        Why(d).ShouldContain(w => w.Contains("AuthExemptSenders"));
    }

    [Fact]
    public void An_untrusted_and_unverified_sender_gets_both_reasons()
    {
        var d = Policy().Decide(Item(), From("noreply@unknown.example", verified: null));
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotTrusted | SuggestReason.SenderNotVerified);
        SuggestReasons.Text(d.SuggestWhy).ShouldBe("sender not trusted or verified");
    }

    [Fact]
    public void An_always_invite_sender_that_is_unverified_is_suggested_and_says_so()
    {
        var p = Policy(("Invitees:Spouse:AlwaysInviteSenders:0", "joint@bank.example"));
        var d = p.Decide(ValidBill(), From("joint@bank.example", verified: null));
        d.SuggestWhy.ShouldBe(SuggestReason.SenderNotVerified);
        Why(d).ShouldContain(w => w.Contains("AlwaysInviteSenders"));
    }

    [Fact]
    public void A_successful_invite_has_no_spouse_reason_and_no_suggestion()
    {
        var d = Policy().Decide(Item(), From("reception@dentist.example"));
        d.Attendees.Select(a => a.Role).ShouldBe([InviteRole.Spouse]);
        d.SuggestSpouse.ShouldBeFalse();
        d.SuggestWhy.ShouldBe(SuggestReason.None);
        Why(d).ShouldNotContain(w => w.StartsWith("Spouse:"));
    }

    [Fact]
    public void Each_other_refusal_names_its_own_cause_and_is_not_a_suggestion()
    {
        var m = From("reception@dentist.example");
        Why(Policy().Decide(Item(invite: false), m)).ShouldContain(w => w.Contains("did not ask for her"));
        Why(Policy().Decide(Item(evidence: "my wife"), m)).ShouldContain(w => w.Contains("evidence it quoted was not found"));
        Why(Policy(("Invitees:Spouse:AllowedKinds:0", "bill")).Decide(Item(), m)).ShouldContain(w => w.Contains("AllowedKinds"));
        Why(Policy(("Invitees:Spouse:Email", ""), ("Invitees:Spouse:Enabled", "false")).Decide(Item(), m)).ShouldContain(w => w.Contains("Spouse.Email is not set"));
        Policy().Decide(Item(invite: false), m).SuggestSpouse.ShouldBeFalse();
    }

    [Fact]
    public void A_failed_sender_check_or_an_unaccepted_item_invites_nothing_and_says_why()
    {
        var failed = Policy().Decide(Item(), From("reception@dentist.example", verified: false));
        failed.Attendees.ShouldBeEmpty();
        failed.SuggestSpouse.ShouldBeFalse();
        Why(failed).ShouldContain(w => w.Contains("FAILED"));

        var review = Policy().Decide(ValidAppt(Saturday, null, true, "partner Sam", ValidationStatus.Review), From("reception@dentist.example"));
        Why(review).ShouldContain(w => w.Contains("not accepted"));
    }

    [Fact]
    public void Work_says_when_the_appointment_is_outside_working_hours()
    {
        var d = Policy(("Invitees:Work:Email", "me@work.example"), ("Invitees:TrustedSenders:0", "@dentist.example")).Decide(Item(), From("reception@dentist.example"));
        Why(d).ShouldContain(w => w.StartsWith("Work:") && w.Contains("outside working hours"));
    }

    [Fact]
    public void The_reasons_never_contain_anything_from_the_email()
    {
        var d = Policy().Decide(Item(), From("noreply@unknown.example", verified: null));
        foreach (var w in Why(d))
        {
            w.ShouldNotContain("unknown.example");   // the sender address
            w.ShouldNotContain("Sam");               // the model's evidence
            w.ShouldNotContain("Bright Dental");     // the sender name
        }
    }

    [Theory]
    [InlineData(null, SuggestReason.None)]
    [InlineData(0L, SuggestReason.None)]
    [InlineData(1L, SuggestReason.SenderNotTrusted)]
    [InlineData(2L, SuggestReason.SenderNotVerified)]
    [InlineData(3L, SuggestReason.SenderNotTrusted | SuggestReason.SenderNotVerified)]
    [InlineData(4L, SuggestReason.None)]     // an unknown bit means nothing
    [InlineData(-1L, SuggestReason.SenderNotTrusted | SuggestReason.SenderNotVerified)]
    public void A_stored_reason_is_read_back_defensively(long? stored, SuggestReason expected) =>
        SuggestReasons.FromStored(stored).ShouldBe(expected);
}
