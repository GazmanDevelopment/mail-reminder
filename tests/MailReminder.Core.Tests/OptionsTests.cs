using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class OptionsTests
{
    [Fact]
    public void Sample_config_binds_every_section()
    {
        Options<WorkerOptions>().PollInterval.ShouldBe(TimeSpan.FromMinutes(10));
        Options<OllamaOptions>().Model.ShouldBe("test-model:latest");
        Options<AccountsOptions>().Gmail.Count.ShouldBe(2);
        Options<CalendarOptions>().GetBillReminderTimeOfDay().ShouldBe(new TimeOnly(9, 0));
        Options<FiltersOptions>().Keywords.ShouldContain("invoice");
        Options<ValidationRulesOptions>().MaxMonthsAhead.ShouldBe(18);
        Options<InviteesOptions>().Work.WorkingHours.DaySet.Count.ShouldBe(5);
        Options<InviteesOptions>().Work.WorkingHours.EndTime.ShouldBe(new TimeOnly(17, 30));
        Options<AlertsOptions>().Topic.ShouldBe("mail-reminder");
        Options<RetentionOptions>().ExtractionDays.ShouldBe(90);
        Options<RetentionOptions>().MessageDetailDays.ShouldBe(30);
    }

    [Fact]
    public void The_larger_context_settings_are_accepted() =>
        Options<OllamaOptions>(("Ollama:NumCtx", "16384"), ("Ollama:MaxInputChars", "48000")).MaxInputChars.ShouldBe(48000);

    [Fact]
    public void The_calendar_account_must_be_one_of_the_configured_microsoft_accounts() =>
        Should.Throw<OptionsValidationException>(() => Options<CalendarOptions>(("Calendar:AccountId", "persnal")));

    private static ServiceProvider NoMicrosoftAccounts(bool dryRun) =>
        new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeClock(NowUtc))
            .AddMailReminderCore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Calendar:AccountId"] = "x", ["Ollama:BaseUrl"] = "http://o:1", ["Ollama:Model"] = "m",
                ["Invitees:Work:WorkingHours:Days:0"] = "Mon", ["Worker:DryRun"] = dryRun ? "true" : "false",
            }).Build())
            .BuildServiceProvider();

    [Fact]
    public void With_no_microsoft_account_dry_run_still_starts_because_the_calendar_is_never_called() =>
        NoMicrosoftAccounts(dryRun: true).GetRequiredService<IOptions<CalendarOptions>>().Value.AccountId.ShouldBe("x");

    [Fact]
    public void Calendar_writes_cannot_be_switched_on_without_a_microsoft_account() =>
        Should.Throw<OptionsValidationException>(() => NoMicrosoftAccounts(dryRun: false).GetRequiredService<IOptions<CalendarOptions>>().Value);

    [Fact]
    public void The_calendar_account_may_be_written_in_any_case() =>
        Options<CalendarOptions>(("Calendar:AccountId", "MS-PERSONAL")).AccountId.ShouldBe("MS-PERSONAL");

    [Fact] public void DryRun_defaults_to_true() => new WorkerOptions().DryRun.ShouldBeTrue();

    [Fact]
    public void Defaults_match_the_plan()
    {
        var w = new WorkerOptions();
        (w.TimeZone, w.BackfillDays, w.MaxMessagesPerCycle).ShouldBe(("Australia/Sydney", 14, 200));
        var o = new OllamaOptions();
        (o.Think, o.NumCtx, o.Temperature, o.MaxInputChars, o.YieldToOtherModels, o.YieldMaxCycles).ShouldBe((false, 8192, 0d, 24000, false, 6));
    }

    [Theory]
    [InlineData("Worker:PollInterval", "00:00:00")]
    [InlineData("Worker:PollInterval", "-00:01:00")]
    [InlineData("Worker:TimeZone", "Mars/Olympus_Mons")]
    [InlineData("Worker:BackfillDays", "0")]
    [InlineData("Worker:HeartbeatPath", "")]
    public void Worker_rejects(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<WorkerOptions>((key, value)));

    [Fact] public void Worker_invalid_poll_interval_text_fails_binding() =>
        Should.Throw<Exception>(() => Options<WorkerOptions>(("Worker:PollInterval", "ten minutes")));

    [Theory]
    [InlineData("Ollama:Model", "")]
    [InlineData("Ollama:BaseUrl", "")]
    [InlineData("Ollama:BaseUrl", "not a url")]
    [InlineData("Ollama:BaseUrl", "ftp://ollama.example")]
    [InlineData("Ollama:Timeout", "00:00:00")]
    [InlineData("Ollama:NumCtx", "10")]
    [InlineData("Ollama:YieldMaxCycles", "-1")]
    [InlineData("Ollama:YieldMaxCycles", "1001")]
    [InlineData("Ollama:MaxInputChars", "60000")]   // more than NumCtx (8192 in the sample) x 3: may not fit the context
    [InlineData("Ollama:Think", "true")]            // think is always off; thinking content is rejected
    public void Ollama_rejects(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<OllamaOptions>((key, value)));

    [Theory]
    [InlineData("Validation:RejectBelowConfidence", "0.9")]   // above ReviewBelowConfidence
    [InlineData("Validation:ReviewBelowConfidence", "1.5")]
    [InlineData("Validation:RejectBelowConfidence", "-0.1")]
    [InlineData("Validation:MaxMonthsAhead", "0")]
    [InlineData("Validation:MaxDaysInPast", "-1")]
    public void Validation_rules_reject(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<ValidationRulesOptions>((key, value)));

    [Theory]
    [InlineData("Calendar:AccountId", "")]
    [InlineData("Calendar:BillReminderTime", "9am")]
    [InlineData("Calendar:BillReminderTime", "25:00")]
    [InlineData("Calendar:BillReminderDaysBefore", "0")]
    [InlineData("Calendar:AppointmentReminderMinutes", "-5")]
    [InlineData("Calendar:AppointmentReminderMinutes", "40321")]
    [InlineData("Calendar:DuplicateWindowMinutes", "-1")]
    [InlineData("Calendar:DuplicateWindowMinutes", "241")]
    [InlineData("Calendar:ShortNoticeReminderMinutes:0", "-1")]
    [InlineData("Calendar:ShortNoticeReminderMinutes:0", "40321")]
    [InlineData("Calendar:DefaultAppointmentMinutes", "0")]
    [InlineData("Calendar:DefaultAppointmentMinutes", "-30")]
    [InlineData("Calendar:DefaultAppointmentMinutes", "1441")]
    public void Calendar_rejects(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<CalendarOptions>((key, value)));

    [Theory]
    [InlineData("Invitees:Work:WorkingHours:End", "07:00")]            // before start
    [InlineData("Invitees:Work:WorkingHours:End", "08:00")]            // equal to start
    [InlineData("Invitees:Work:WorkingHours:Start", "8am")]
    [InlineData("Invitees:Work:WorkingHours:Days:0", "Funday")]
    [InlineData("Invitees:Spouse:Email", "not-an-address")]
    [InlineData("Invitees:Work:Email", "<work address>")]
    [InlineData("Invitees:Spouse:TrustedSendersOnly", "false")]
    [InlineData("Invitees:Spouse:AllowedKinds:0", "meeting")]
    [InlineData("Invitees:Work:Email", "partner@example.com")]            // same as spouse
    [InlineData("Invitees:TrustedSenders:0", "dentist.example")]          // missing '@'
    [InlineData("Invitees:TrustedSenders:0", "@")]
    [InlineData("Invitees:Spouse:AlwaysInviteSenders:0", "card.example")]   // missing '@'
    [InlineData("Invitees:Spouse:AlwaysInviteSenders:0", "@")]
    [InlineData("Invitees:AuthExemptSenders:0", "@dentist.example")]       // a domain is never allowed here
    [InlineData("Invitees:AuthExemptSenders:0", "dentist.example")]
    [InlineData("Invitees:AuthExemptSenders:0", "<me>")]
    [InlineData("Invitees:AuthExemptSenders:0", "me@elsewhere.example")]    // valid, but not trusted
    public void Invitees_reject(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<InviteesOptions>((key, value)));

    [Fact]
    public void The_auth_exempt_list_is_empty_by_default_and_takes_a_trusted_full_address_in_any_case()
    {
        Options<InviteesOptions>().AuthExemptSenders.ShouldBeEmpty();
        Options<InviteesOptions>(("Invitees:AuthExemptSenders:0", "Reception@Dentist.example")).AuthExemptSenders.ShouldBe(["Reception@Dentist.example"]);   // trusted through its domain
        Options<InviteesOptions>(("Invitees:AuthExemptSenders:0", "joint@bank.example"), ("Invitees:Spouse:AlwaysInviteSenders:0", "joint@bank.example"))
            .AuthExemptSenders.ShouldBe(["joint@bank.example"]);                                                                                           // or through AlwaysInviteSenders
    }

    [Fact]
    public void Invitees_allow_blank_addresses_so_a_role_can_be_left_unconfigured()
    {
        Options<InviteesOptions>(("Invitees:Spouse:Email", ""), ("Invitees:Spouse:Enabled", "false")).Spouse.Email.ShouldBe("");
        Options<InviteesOptions>(("Invitees:Work:Email", ""), ("Invitees:Work:Enabled", "false")).Work.Email.ShouldBe("");
        // With no work address, missing working hours are not an error.
        Options<InviteesOptions>(("Invitees:Work:Email", ""), ("Invitees:Work:Enabled", "false"), ("Invitees:Work:WorkingHours:Days:0", ""), ("Invitees:Work:WorkingHours:Start", "bad"));
    }

    [Theory]
    [InlineData("Invitees:Spouse:Email", "Invitees:Spouse:Enabled")]
    [InlineData("Invitees:Work:Email", "Invitees:Work:Enabled")]
    public void A_role_cannot_be_switched_on_without_an_address(string emailKey, string enabledKey)
    {
        Should.Throw<OptionsValidationException>(() => Options<InviteesOptions>((emailKey, ""), (enabledKey, "true")));
        Should.Throw<OptionsValidationException>(() => Options<InviteesOptions>((emailKey, "not-an-address"), (enabledKey, "true")));
    }

    [Fact]
    public void Work_with_no_trusted_senders_is_a_clear_startup_error_unless_trust_is_relaxed()
    {
        var noneListed = new InviteesOptions { Work = { Enabled = true, Email = "me@work.example", WorkingHours = { Days = ["Mon"] } } };
        var errors = noneListed.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(noneListed)).Select(r => r.ErrorMessage).ToList();
        errors.ShouldContain(e => e!.Contains("TrustedSenders"));

        noneListed.Work.TrustedSendersOnly = false;
        noneListed.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(noneListed)).ShouldBeEmpty();
    }

    [Fact] public void A_microsoft_account_can_pin_the_server_that_must_have_written_the_verdict() =>
        Options<AccountsOptions>(("Accounts:Microsoft:0:TrustedAuthservId", "hotmail.com")).Microsoft[0].TrustedAuthservId.ShouldBe("hotmail.com");

    [Fact]
    public void Invites_are_off_and_senders_must_be_verified_unless_configured_otherwise()
    {
        var fresh = new InviteesOptions();
        (fresh.Spouse.Enabled, fresh.Work.Enabled, fresh.RequireAuthenticatedSender, fresh.Work.TrustedSendersOnly).ShouldBe((false, false, true, true));
    }

    [Theory]
    [InlineData("Accounts:Gmail:1:Id", "ms-personal")]   // duplicate id
    [InlineData("Accounts:Gmail:1:Id", "")]
    [InlineData("Accounts:Gmail:1:Mode", "Pigeon")]
    public void Accounts_reject(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<AccountsOptions>((key, value)));

    [Theory]
    [InlineData("Retention:ExtractionDays", "0")]
    [InlineData("Retention:MessageLogDays", "0")]
    [InlineData("Retention:MessageDetailDays", "0")]
    [InlineData("Retention:MessageDetailDays", "366")]
    [InlineData("Retention:MessageDetailDays", "-1")]
    public void Retention_rejects(string key, string value) => Should.Throw<OptionsValidationException>(() => Options<RetentionOptions>((key, value)));

    [Fact]
    public void The_detail_days_never_outlast_the_message_log_and_an_old_short_log_setting_still_starts()
    {
        var o = Options<RetentionOptions>(("Retention:MessageLogDays", "14"));   // set before the detail setting existed
        o.GetEffectiveMessageDetailDays().ShouldBe(14);
        Options<RetentionOptions>().GetEffectiveMessageDetailDays().ShouldBe(30);
        Options<RetentionOptions>(("Retention:MessageDetailDays", "7")).GetEffectiveMessageDetailDays().ShouldBe(7);
    }

    [Fact]
    public void Core_services_resolve_from_the_container()
    {
        var p = Provider();
        p.GetService(typeof(IItemValidator)).ShouldBeOfType<ItemValidator>();
        p.GetService(typeof(IInvitePolicy)).ShouldBeOfType<InvitePolicy>();
        p.GetService(typeof(EventBuilder)).ShouldNotBeNull();
    }
}
