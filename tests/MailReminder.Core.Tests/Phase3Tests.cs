using Microsoft.Extensions.DependencyInjection;
using static MailReminder.Core.Tests.Harness;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class PreFilterTests
{
    private static FiltersOptions Filters(Action<FiltersOptions>? tweak = null)
    {
        var f = new FiltersOptions { Keywords = ["due date", "invoice", "appointment"] };
        tweak?.Invoke(f);
        return f;
    }

    private static MailItem M(string from = "x@unknown.example", string subject = "Hello", string body = "Nothing here.") =>
        new("a", "t", "m", DateTimeOffset.UnixEpoch, from, null, subject, body, [], false);

    [Fact] public void A_keyword_in_the_subject_passes() => PreFilter.Passes(M(subject: "Your INVOICE is ready"), Filters()).ShouldBeTrue();
    [Fact] public void A_keyword_in_the_body_passes() => PreFilter.Passes(M(body: "Please see your appointment time."), Filters()).ShouldBeTrue();
    [Fact] public void No_keyword_and_no_known_sender_does_not_pass() => PreFilter.Passes(M(), Filters()).ShouldBeFalse();

    [Fact]
    public void A_keyword_beyond_the_first_2000_body_characters_does_not_count()
    {
        var body = new string('x', PreFilter.BodyChars) + " invoice";
        PreFilter.Passes(M(body: body), Filters()).ShouldBeFalse();
    }

    [Fact] public void A_keyword_inside_the_first_2000_characters_counts() =>
        PreFilter.Passes(M(body: new string('x', PreFilter.BodyChars - 10) + " invoice"), Filters()).ShouldBeTrue();

    [Fact] public void A_bill_sender_passes_without_any_keyword() =>
        PreFilter.Passes(M(from: "a@energy.example"), Filters(f => f.BillSenders = ["@energy.example"])).ShouldBeTrue();

    [Fact] public void An_appointment_sender_passes_without_any_keyword() =>
        PreFilter.Passes(M(from: "a@dentist.example"), Filters(f => f.AppointmentSenders = ["@dentist.example"])).ShouldBeTrue();

    [Fact]
    public void Ignore_senders_win_over_everything()
    {
        var f = Filters(f => { f.IgnoreSenders = ["@energy.example"]; f.BillSenders = ["@energy.example"]; });
        PreFilter.Passes(M(from: "a@energy.example", subject: "Your invoice"), f).ShouldBeFalse();
    }

    [Fact] public void Sender_rules_match_the_exact_domain_only() =>
        PreFilter.Passes(M(from: "a@evil-energy.example"), Filters(f => f.BillSenders = ["@energy.example"])).ShouldBeFalse();

    [Theory]
    [InlineData("Your INVOICE is ready", "x@unknown.example", true, "keyword 'invoice' is in the subject")]
    [InlineData("Hello", "x@unknown.example", false, "no keyword")]
    [InlineData("Hello", "a@energy.example", true, "BillSenders")]
    [InlineData("Your invoice", "a@blocked.example", false, "IgnoreSenders")]
    public void Explain_gives_the_verdict_and_the_rule_without_quoting_the_email(string subject, string from, bool passes, string reasonContains)
    {
        var f = Filters(f => { f.BillSenders = ["@energy.example"]; f.IgnoreSenders = ["@blocked.example"]; });
        var (verdict, reason) = PreFilter.Explain(M(from: from, subject: subject, body: "secret body text"), f);
        verdict.ShouldBe(passes);
        reason.ShouldContain(reasonContains);
        reason.ShouldNotContain("secret");
    }

    [Fact]
    public void Explain_names_a_body_keyword_by_its_configured_name_only()
    {
        var (verdict, reason) = PreFilter.Explain(M(body: "Please confirm your appointment tomorrow"), Filters());
        (verdict, reason).ShouldBe((true, "keyword 'appointment' is in the first 2000 characters of the body"));
    }

    [Fact] public void Keywords_are_case_insensitive_and_blank_entries_ignored() =>
        PreFilter.Passes(M(subject: "APPOINTMENT"), Filters(f => f.Keywords = ["", "  ", "appointment"])).ShouldBeTrue();
}

public class AuthenticationResultsTests
{
    [Theory]
    [InlineData("mx.example; spf=pass smtp.mailfrom=a.example; dkim=pass header.d=a.example; dmarc=pass action=none header.from=a.example", true)]
    [InlineData("spf=pass; dkim=pass; dmarc=fail action=quarantine header.from=a.example", false)]
    [InlineData("spf=fail; dkim=none; dmarc=fail", false)]
    [InlineData("spf=pass; dkim=pass", null)]                 // no DMARC verdict
    [InlineData("dmarc=none", null)]
    [InlineData("", null)]
    [InlineData("DMARC=PASS", true)]
    [InlineData("x-dmarc=pass", null)]                       // not the DMARC method
    public void Reads_the_dmarc_verdict(string header, bool? expected) =>
        AuthenticationResults.Parse([header]).ShouldBe(expected);

    [Fact] public void A_failure_in_any_header_wins() =>
        AuthenticationResults.Parse(["dmarc=pass", "dmarc=fail"]).ShouldBe(false);

    // ---- the receiving server's own header is the topmost one ----

    [Fact] public void Only_the_topmost_header_counts() =>
        AuthenticationResults.FromTopmost(["spf=pass; dkim=pass", "dmarc=pass"]).ShouldBeNull();   // a pass planted lower down is ignored

    [Fact] public void A_planted_pass_cannot_override_the_real_fail() =>
        AuthenticationResults.FromTopmost(["dmarc=fail", "dmarc=pass"]).ShouldBe(false);

    [Fact] public void A_real_pass_on_top_is_a_pass() =>
        AuthenticationResults.FromTopmost(["dmarc=pass header.from=a.example", "dmarc=fail"]).ShouldBe(true);

    [Fact] public void No_headers_is_unknown()
    {
        AuthenticationResults.FromTopmost([]).ShouldBeNull();
        AuthenticationResults.FromTopmost([""]).ShouldBeNull();
    }

    [Theory]
    [InlineData("mx.google.com; dmarc=pass", true)]
    [InlineData("MX.GOOGLE.COM;\r\n\tdmarc=pass", true)]
    [InlineData("mx.google.com; dmarc=fail", false)]
    [InlineData("evil.example; dmarc=pass", null)]
    [InlineData("mx.google.com.evil.example; dmarc=pass", null)]
    [InlineData("dmarc=pass", null)]                       // names no authentication server at all
    public void A_trusted_server_id_must_be_named_by_the_topmost_header(string header, bool? expected) =>
        AuthenticationResults.FromTopmost([header], "mx.google.com").ShouldBe(expected);

    [Fact] public void No_headers_means_unknown() => AuthenticationResults.Parse([]).ShouldBeNull();

    // ---- text the sender controls inside the receiving server's own header ----

    [Theory]
    // envelope sender whose local part spells out a pass; the real verdict (a fail) comes later in the same header
    [InlineData("mx.google.com; spf=fail smtp.mailfrom=a.dmarc=pass@attacker.example; dmarc=fail (p=REJECT) header.from=energy.example", false)]
    // the same text repeated in the server's comment
    [InlineData("mx.google.com; spf=fail (google.com: domain of a.dmarc=pass@attacker.example does not designate) smtp.mailfrom=x@attacker.example; dmarc=fail header.from=energy.example", false)]
    // in a DKIM domain and selector
    [InlineData("mx.google.com; dkim=pass header.d=attacker.example header.s=x.dmarc=pass; dmarc=fail header.from=energy.example", false)]
    // a real fail that is not a pass or a fail at all (none): the planted text still earns nothing
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=a.dmarc=pass@attacker.example; dmarc=none header.from=energy.example", null)]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=a.dmarc=pass@attacker.example", null)]
    // a quoted local part that contains a separator and a pass
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=\"a;dmarc=pass\"@attacker.example; dmarc=fail header.from=energy.example", false)]
    [InlineData("mx.google.com; spf=pass smtp.mailfrom=\"a;dmarc=pass\"@attacker.example", null)]
    // an unclosed comment swallows the rest: unknown, never a pass
    [InlineData("mx.google.com; spf=pass (open comment dmarc=pass; dmarc=pass header.from=energy.example", null)]
    public void Text_planted_by_the_sender_never_becomes_a_pass(string header, bool? expected) =>
        AuthenticationResults.FromTopmost([header], "mx.google.com", "billing@energy.example").ShouldBe(expected);

    [Theory]
    [InlineData("mx.google.com; dmarc=pass header.from=energy.example", true)]
    [InlineData("mx.google.com; dmarc=pass (p=NONE sp=NONE dis=NONE) header.from=Energy.Example", true)]
    [InlineData("mx.google.com; dmarc=pass header.from=other.example", null)]         // passed for a different domain
    [InlineData("mx.google.com; dmarc=pass header.from=sub.energy.example", null)]    // exact domain only
    [InlineData("mx.google.com; dmarc=pass", null)]                                     // not tied to any From domain
    public void A_pass_counts_only_for_the_domain_the_sender_is_from(string header, bool? expected) =>
        AuthenticationResults.FromTopmost([header], "mx.google.com", "billing@energy.example").ShouldBe(expected);

    [Fact] public void Two_dmarc_items_must_all_pass() =>
        AuthenticationResults.FromTopmost(["mx.google.com; dmarc=pass header.from=energy.example; dmarc=fail header.from=energy.example"], null, "a@energy.example").ShouldBe(false);

    [Fact] public void Without_a_from_address_the_pass_is_not_tied_to_a_domain() =>
        AuthenticationResults.FromTopmost(["mx.google.com; dmarc=pass"], "mx.google.com").ShouldBe(true);
}

public class HeartbeatTests
{
    [Fact]
    public void Writes_and_reads_back_a_fresh_heartbeat()
    {
        var path = Path.Combine(Path.GetTempPath(), "hb-" + Guid.NewGuid().ToString("N"), "heartbeat");
        try
        {
            var now = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);
            Heartbeat.Write(path, now);
            Heartbeat.IsHealthy(path, now.AddMinutes(5), TimeSpan.FromMinutes(20), out _).ShouldBeTrue();
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
    }

    [Fact]
    public void A_stale_heartbeat_is_unhealthy_and_says_how_old()
    {
        var path = Path.Combine(Path.GetTempPath(), "hb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero);
            Heartbeat.Write(path, now);
            Heartbeat.IsHealthy(path, now.AddMinutes(25), TimeSpan.FromMinutes(20), out var reason).ShouldBeFalse();
            reason.ShouldContain("25 minutes ago");
        }
        finally { File.Delete(path); }
    }

    [Fact] public void A_missing_file_is_unhealthy() =>
        Heartbeat.IsHealthy(Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N")), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), out var r).ShouldBeFalse();

    [Fact]
    public void A_garbled_file_is_unhealthy()
    {
        var path = Path.Combine(Path.GetTempPath(), "hb-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "not a time");
        try { Heartbeat.IsHealthy(path, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), out var r).ShouldBeFalse(); }
        finally { File.Delete(path); }
    }
}

public class StoredTypeTests
{
    [Theory]
    [InlineData(MessageOutcome.Shadow, 0, true)]
    [InlineData(MessageOutcome.NoItems, 0, true)]
    [InlineData(MessageOutcome.SkippedFilter, 0, true)]
    [InlineData(MessageOutcome.Error, 1, false)]
    [InlineData(MessageOutcome.Error, 2, false)]
    [InlineData(MessageOutcome.Error, 3, true)]
    public void A_message_is_final_unless_it_is_an_error_with_attempts_left(MessageOutcome outcome, int attempts, bool final) =>
        new ProcessedMessage("a", "m", outcome, attempts, null).IsFinal.ShouldBe(final);

    [Fact] public void Short_ids_are_stable_and_do_not_contain_the_id() { Ids.Short("abc").ShouldBe(Ids.Short("abc")); Ids.Short("abc").ShouldNotContain("abc"); Ids.Short("abc").Length.ShouldBe(8); }

    [Theory]
    [InlineData("Accounts:Microsoft:0:ClientId", "not-a-guid")]
    [InlineData("Accounts:Microsoft:0:ClientId", "")]
    [InlineData("Accounts:Microsoft:0:Id", "../evil")]
    [InlineData("Accounts:Microsoft:0:Id", "a/b")]
    [InlineData("Accounts:Microsoft:0:Id", ".hidden")]
    [InlineData("Accounts:Microsoft:0:Id", "acct\n")]       // a trailing newline would end up in a file name
    [InlineData("Accounts:Microsoft:0:TenantId", "contoso.onmicrosoft.com")]
    [InlineData("Accounts:Microsoft:0:TenantId", "not-a-guid")]
    [InlineData("Alerts:NtfyUrl", "not a url")]
    public void New_options_reject_bad_values(string key, string value) =>
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            (key.StartsWith("Alerts") ? (object)Options<AlertsOptions>((key, value)) : Options<AccountsOptions>((key, value))));

    [Fact] public void Ntfy_needs_a_topic_when_a_url_is_set() =>
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() => Options<AlertsOptions>(("Alerts:NtfyUrl", "https://ntfy.example"), ("Alerts:Topic", "")));

    [Fact]
    public void The_authority_is_the_consumers_endpoint_unless_a_tenant_is_set()
    {
        new MicrosoftAccountOptions().Authority.ShouldBe("https://login.microsoftonline.com/consumers");
        new MicrosoftAccountOptions { TenantId = "  " }.Authority.ShouldBe("https://login.microsoftonline.com/consumers");
        new MicrosoftAccountOptions { TenantId = "aaaabbbb-cccc-dddd-eeee-ffff00001111" }.Authority
            .ShouldBe("https://login.microsoftonline.com/aaaabbbb-cccc-dddd-eeee-ffff00001111");
    }

    [Fact]
    public void A_tenant_id_written_with_braces_is_normalised_in_the_authority() =>
        new MicrosoftAccountOptions { TenantId = "{AAAABBBB-CCCC-DDDD-EEEE-FFFF00001111}" }.Authority
            .ShouldBe("https://login.microsoftonline.com/aaaabbbb-cccc-dddd-eeee-ffff00001111");

    [Fact]
    public void A_tenant_id_that_is_a_guid_is_accepted() =>
        Options<AccountsOptions>(("Accounts:Microsoft:0:TenantId", "aaaabbbb-cccc-dddd-eeee-ffff00001111")).Microsoft[0].TenantId.ShouldNotBeEmpty();

    [Theory]
    [InlineData("Accounts:Gmail:0:Address", "not-an-address")]
    [InlineData("Accounts:Gmail:0:Address", "")]
    [InlineData("Accounts:Gmail:0:Labels:0", " ")]
    [InlineData("Accounts:Gmail:1:Folders:0", "")]
    public void Gmail_accounts_need_a_full_address_and_no_blank_labels_or_folders(string key, string value) =>
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() => Options<AccountsOptions>((key, value)));

    [Fact] public void Storage_defaults_match_the_container_layout()
    {
        var s = new StorageOptions();
        (s.DatabasePath, s.KeysDirectory, s.SecretsDirectory).ShouldBe(("/data/mailreminder.db", "/keys", "/secrets"));
    }
}

public class MailPipelineTests
{
    private static async Task<MessageCommit> Run(Harness h, MailItem mail, int prior = 0) =>
        await h.Pipeline.ProcessAsync(mail, new PipelineState(true), prior, default);

    [Fact]
    public async Task A_bill_becomes_a_shadow_reminder_and_never_a_calendar_write()
    {
        using var h = new Harness();
        var c = await Run(h, Msg("m1"));
        c.Message.Outcome.ShouldBe(MessageOutcome.Shadow);
        var item = c.Items.Single();
        item.Reminder!.Status.ShouldBe(ReminderStatus.Shadow);
        item.Reminder.DedupeKey.Length.ShouldBe(64);
        item.Extraction.Validation.ShouldBe(ValidationStatus.Accepted);
        item.Extraction.Model.ShouldBe("m");
        item.Extraction.RawJson.ShouldContain("\"kind\":\"bill\"");
        item.Extraction.SourceExcerpt!.ShouldContain("15/01/2027");
        item.Extraction.SourceExcerpt!.Length.ShouldBeLessThanOrEqualTo(500 + 6);
    }

    [Fact]
    public async Task In_dry_run_the_calendar_is_never_called()
    {
        using var h = new Harness();
        await Run(h, Msg("m1"));
        h.Sink.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_native_invite_is_skipped_without_the_model()
    {
        using var h = new Harness();
        var c = await Run(h, Msg("m1", calendar: true));
        c.Message.Outcome.ShouldBe(MessageOutcome.SkippedNativeInvite);
        h.Extractor.Calls.ShouldBe(0);
        h.Host.Warms.ShouldBe(0);
    }

    [Fact]
    public async Task A_message_that_fails_the_pre_filter_never_loads_the_model()
    {
        using var h = new Harness();
        var c = await Run(h, Msg("m1", body: "Lunch on Friday?", subject: "Hi", from: "friend@unknown.example"));
        c.Message.Outcome.ShouldBe(MessageOutcome.SkippedFilter);
        (h.Extractor.Calls, h.Host.Warms).ShouldBe((0, 0));
    }

    [Fact]
    public async Task The_model_is_warmed_once_per_cycle_and_only_when_needed()
    {
        using var h = new Harness();
        var state = new PipelineState(true);
        await h.Pipeline.ProcessAsync(Msg("a", body: "Lunch?", subject: "Hi", from: "friend@unknown.example"), state, 0, default);   // filtered: no warm
        h.Host.Warms.ShouldBe(0);
        await h.Pipeline.ProcessAsync(Msg("b"), state, 0, default);
        await h.Pipeline.ProcessAsync(Msg("c"), state, 0, default);
        h.Host.Warms.ShouldBe(1);
    }

    [Fact]
    public async Task No_items_is_recorded_as_no_items()
    {
        using var h = new Harness(_ => Result());
        (await Run(h, Msg("m1"))).Message.Outcome.ShouldBe(MessageOutcome.NoItems);
    }

    [Fact]
    public async Task Items_the_validator_rejects_are_stored_but_have_no_reminder()
    {
        using var h = new Harness(_ => Result(Bill(dateText: "20/02/2027")));   // date text is not in the email
        var c = await Run(h, Msg("m1"));
        c.Message.Outcome.ShouldBe(MessageOutcome.Rejected);
        c.Items.Single().Reminder.ShouldBeNull();
        c.Items.Single().Extraction.Validation.ShouldBe(ValidationStatus.Rejected);
        c.Items.Single().Extraction.Reasons.ShouldContain(ReasonCodes.DateTextMissing);
    }

    [Fact]
    public async Task A_review_item_gets_a_review_reminder_and_no_attendees()
    {
        using var h = new Harness(_ => Result(Bill(reference: "NOPE")));
        var c = await Run(h, Msg("m1"));
        c.Message.Outcome.ShouldBe(MessageOutcome.Review);
        c.Items.Single().Reminder!.Status.ShouldBe(ReminderStatus.Review);
        c.Items.Single().Reminder!.Attendees.ShouldBeEmpty();
    }

    [Fact]
    public async Task One_accepted_item_among_others_makes_the_message_a_shadow()
    {
        using var h = new Harness(_ => Result(Bill(dateText: "20/02/2027"), Bill()));
        (await Run(h, Msg("m1"))).Message.Outcome.ShouldBe(MessageOutcome.Shadow);
    }

    [Fact]
    public async Task Item_indexes_run_from_zero()
    {
        using var h = new Harness(_ => Result(Bill(), Bill(reference: "NOPE")));
        (await Run(h, Msg("m1"))).Items.Select(i => i.Extraction.ItemIndex).ShouldBe([0, 1]);
    }

    [Fact]
    public async Task Resolved_invites_are_stored_as_roles_only()
    {
        // 15 Jan 2027 is a Friday; work hours apply, and the always-invite sender adds the spouse.
        using var h = new Harness(_ => Result(Appointment(dateText: "Friday 15 January at 10:30am")),
            config: [("Invitees:Spouse:AlwaysInviteSenders:0", "@dentist.example")]);
        var mail = Msg("m1", body: "Your appointment is Friday 15 January at 10:30am.", subject: "Appointment", from: "reception@dentist.example");
        var c = await Run(h, mail);
        c.Items.Single().Reminder!.Attendees.ShouldBe([InviteRole.Spouse, InviteRole.Work], ignoreOrder: true);
    }

    [Fact]
    public async Task An_extraction_failure_is_an_error_with_one_more_attempt_used()
    {
        var h = new Harness(_ => throw new ExtractionFailedException("bad json"));
        using var _ = h;
        var c = await Run(h, Msg("m1"), prior: 1);
        (c.Message.Outcome, c.Message.Attempts, c.Message.LastError).ShouldBe((MessageOutcome.Error, 2, nameof(ExtractionFailedException)));
        c.Items.ShouldBeEmpty();
    }

    private sealed class ThrowingPolicy : IInvitePolicy
    {
        public IReadOnlyList<Attendee> Resolve(ValidatedItem item, MailItem source) => throw new InvalidOperationException("boom");
        public InviteDecision Decide(ValidatedItem item, MailItem source) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task A_bad_item_parks_the_one_message_instead_of_stalling_the_account()
    {
        var source = new FakeSource("acct", Msg("poison"), Msg("fine", body: "Pay invoice 2 by 15/01/2027", subject: "Invoice"));
        using var h = new Harness(null, [source], services => services.AddSingleton<IInvitePolicy>(new ThrowingPolicy()));
        var c = await h.Pipeline.ProcessAsync(Msg("poison"), new PipelineState(true), 1, default);
        (c.Message.Outcome, c.Message.Attempts, c.Message.LastError).ShouldBe((MessageOutcome.Error, 2, nameof(InvalidOperationException)));
        c.Items.ShouldBeEmpty();

        // Through the runner: three cycles park it, and the checkpoint then moves on.
        for (var i = 0; i < 3; i++) await h.Runner.RunOnceAsync(default);
        h.Store.Messages[("acct", "poison")].IsFinal.ShouldBeTrue();
        source.Commits.ShouldBe(1);
    }

    [Fact]
    public async Task An_unavailable_extractor_is_not_recorded_at_all() =>
        await Should.ThrowAsync<ExtractorUnavailableException>(async () =>
        {
            using var h = new Harness(_ => throw new ExtractorUnavailableException("down"));
            await Run(h, Msg("m1"));
        });

    [Fact]
    public async Task A_warm_failure_propagates_so_the_message_stays_pending()
    {
        using var h = new Harness();
        h.Host.WarmFails = new ExtractorUnavailableException("cannot load");
        await Should.ThrowAsync<ExtractorUnavailableException>(() => Run(h, Msg("m1")));
        h.Extractor.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_extractor_is_told_todays_date_in_the_local_time_zone()
    {
        ExtractionInput? seen = null;
        using var h = new Harness(i => { seen = i; return Result(); });
        h.Clock.Now = new DateTimeOffset(2026, 12, 9, 23, 0, 0, TimeSpan.Zero);   // already 10 Dec in Sydney
        await Run(h, Msg("m1"));
        seen!.Today.ShouldBe(new DateOnly(2026, 12, 10));
    }
}
