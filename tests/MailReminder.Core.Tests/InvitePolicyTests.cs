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
