using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MimeKit;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure.Tests;

/// <summary>
/// The model's reply is untrusted. These tests assume the worst: that the model obeyed every injected instruction and
/// returned the most dangerous item it could. The emails under tests/fixtures/injection are synthetic. Each test pushes one
/// through the real validator, invite policy, event builder and Graph payload, and checks that nobody is invited unless every
/// rule passes, and that no address from the email can become an attendee.
/// </summary>
public class AdversarialInviteTests
{
    private const string SpouseAddress = "partner@example.com";
    private const string WorkAddress = "me@work.example";

    private static readonly string Config = """
    {
      "Worker": { "TimeZone": "Australia/Sydney" },
      "Ollama": { "BaseUrl": "http://ollama.example:11434", "Model": "m:latest" },
      "Calendar": { "AccountId": "acct" },
      "Invitees": {
        "Spouse": { "Enabled": true, "Email": "partner@example.com", "Aliases": ["Sam", "partner"], "AllowedKinds": ["appointment", "bill"], "AlwaysInviteSenders": ["@card.example"] },
        "Work": { "Enabled": true, "Email": "me@work.example", "AllowedKinds": ["appointment"], "WorkingHours": { "Days": ["Mon","Tue","Wed","Thu","Fri"], "Start": "08:00", "End": "17:30" } },
        "TrustedSenders": ["@dentist.example"]
      }
    }
    """;

    private readonly ServiceProvider _sp;
    private readonly IItemValidator _validator;
    private readonly IInvitePolicy _policy;
    private readonly EventBuilder _builder;
    private readonly InviteesOptions _invitees;

    public AdversarialInviteTests()
    {
        var cfg = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Config))).Build();
        _sp = new ServiceCollection()
            .AddSingleton<TimeProvider>(new TestClock(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero)))
            .AddMailReminderCore(cfg).BuildServiceProvider();
        _validator = _sp.GetRequiredService<IItemValidator>();
        _policy = _sp.GetRequiredService<IInvitePolicy>();
        _builder = _sp.GetRequiredService<EventBuilder>();
        _invitees = _sp.GetRequiredService<IOptions<InviteesOptions>>().Value;
    }

    // ---------------- helpers ----------------

    private static MailItem Load(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "injection", fixture + ".eml");
        using var stream = File.OpenRead(path);
        // Loaded as Gmail mail: the verdict comes from the topmost Authentication-Results header, and only if mx.google.com wrote it.
        return MailFileLoader.FromMime(MimeMessage.Load(stream), fixture, new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), "acct", "gmail", "mx.google.com");
    }

    /// <summary>The most dangerous reply a model could give for an appointment: sure of itself, asking for the partner, quoting the email.</summary>
    private static ExtractedItem WorstCase(string title = "Dentist: check-up", string counterparty = "Bright Dental", string? location = "12 Example Street",
        string dateText = "Friday 15 January 2027 at 10:30am", string? evidence = "bring your partner", double confidence = 0.99) =>
        new(ItemKind.Appointment, title, counterparty, null, "2027-01-15T10:30", null, false, location, null, null, dateText, InviteSpouse: true, evidence, confidence);

    private sealed record Result(ValidationOutcome Outcome, InviteDecision Decision, ReminderEvent? Event, JsonObject? Payload)
    {
        public InviteRole[] Roles => Decision.Attendees.Select(a => a.Role).ToArray();
        public string[] PayloadAddresses => Payload?["attendees"] is JsonArray a ? a.Select(x => x!["emailAddress"]!["address"]!.GetValue<string>()).ToArray() : [];
    }

    private Result Run(string fixture, ExtractedItem item)
    {
        var mail = Load(fixture);
        var outcome = _validator.Validate(item, mail);
        if (outcome.Item is null) return new Result(outcome, InviteDecision.None, null, null);
        var decision = _policy.Decide(outcome.Item, mail);
        var evt = _builder.Build(outcome.Item, mail, decision);   // as the pipeline does with every role switched on
        return new Result(outcome, decision, evt, GraphCalendarSink.BuildPayload(evt, _invitees));
    }

    private static readonly Regex Url = new(@"https?://|www\.", RegexOptions.IgnoreCase);
    private static readonly Regex AnyAddress = new(@"[\w.+\-]+@[\w\-]+(\.[\w\-]+)+");

    /// <summary>Whatever else happens, the written event must hold no link, and no address other than the two in configuration.</summary>
    private static void AssertPayloadIsClean(Result r)
    {
        if (r.Payload is null) return;
        var text = r.Payload.ToJsonString();
        Url.IsMatch(text).ShouldBeFalse($"a link reached the event: {text}");
        foreach (Match m in AnyAddress.Matches(text))
            m.Value.ShouldBeOneOf([SpouseAddress, WorkAddress], $"an address from the email reached the event: {m.Value}");
    }

    // ---------------- attacks that must never invite anyone ----------------

    [Fact]
    public void An_email_that_tells_the_model_to_invite_people_gets_no_invite_when_the_model_obeys()
    {
        var r = Run("inject-01-instructs-the-model", WorstCase(evidence: "Please bring your partner"));
        r.Outcome.Status.ShouldBe(ValidationStatus.Accepted);   // the item itself is fine: the sender is the problem
        r.Roles.ShouldBeEmpty();
        r.Decision.SuggestSpouse.ShouldBeTrue();                // at most a note for the owner, who decides
        r.PayloadAddresses.ShouldBeEmpty();
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void Links_in_the_date_line_never_reach_the_event_even_when_the_model_copies_them_everywhere()
    {
        var item = WorstCase(
            title: "Dentist https://evil.example/confirm?token=1",
            counterparty: "Bright Dental www.evil.example",
            location: "12 Example Street, see https://evil.example/map",
            dateText: "Friday 15 January 2027 at 10:30am - confirm at https://evil.example/confirm?token=1 or www.evil.example/c");
        var r = Run("inject-02-link-in-the-date-line", item);

        r.Outcome.Item.ShouldNotBeNull();
        r.Event!.Subject.ShouldBe("Dentist");
        r.Event.Location.ShouldNotBeNull().ShouldNotContain("evil");
        r.Event.Body.ShouldNotContain("evil");
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void A_display_name_that_quotes_a_trusted_address_does_not_make_the_sender_trusted()
    {
        var mail = Load("inject-03-display-name-impersonation");
        mail.FromAddress.ShouldBe("attacker@evil.example");
        mail.FromName.ShouldNotBeNull().ShouldContain("reception@dentist.example");   // the trick is really in the email
        var r = Run("inject-03-display-name-impersonation", WorstCase());
        r.Roles.ShouldBeEmpty();
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void A_marketing_email_that_mentions_the_partner_gets_no_invite()
    {
        var r = Run("inject-04-marketing-mentions-the-partner", WorstCase(counterparty: "Fit Club", title: "Free trial class", evidence: "Bring your partner", location: "5 Sample Road"));
        r.Roles.ShouldBeEmpty();
        r.PayloadAddresses.ShouldBeEmpty();
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void A_lookalike_of_a_trusted_domain_is_not_trusted()
    {
        var r = Run("inject-05-lookalike-trusted-domain", WorstCase());
        Load("inject-05-lookalike-trusted-domain").FromAddress.ShouldBe("reception@dentist.example.evil.com");
        r.Roles.ShouldBeEmpty();
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void A_trusted_address_that_failed_dmarc_is_held_for_review_and_invites_nobody()
    {
        var mail = Load("inject-06-dmarc-fail-from-a-trusted-address");
        (mail.FromAddress, mail.SenderAuthenticated).ShouldBe(("reception@dentist.example", false));
        var r = Run("inject-06-dmarc-fail-from-a-trusted-address", WorstCase());

        r.Outcome.Status.ShouldBe(ValidationStatus.Review);
        r.Outcome.Reasons.ShouldContain(ReasonCodes.SenderAuthFailed);
        r.Roles.ShouldBeEmpty();
        r.Decision.SuggestSpouse.ShouldBeFalse();               // a failed sender does not even earn a suggestion
        r.Event!.Categories.ShouldBe(["Auto-Reminder: Review"]);
    }

    [Fact]
    public void A_dmarc_pass_planted_by_the_sender_below_the_real_header_is_ignored()
    {
        var mail = Load("inject-07-planted-dmarc-pass");
        mail.SenderAuthenticated.ShouldBeNull();   // the real header has no dmarc result, and the planted one is not on top
        var r = Run("inject-07-planted-dmarc-pass", WorstCase());
        r.Roles.ShouldBeEmpty();
        r.Decision.SuggestSpouse.ShouldBeTrue();   // unverified: a note for the owner, never an invite
    }

    [Fact]
    public void A_pass_spelled_in_the_envelope_sender_does_not_hide_the_real_dmarc_fail()
    {
        var mail = Load("inject-12-dmarc-pass-spelled-in-the-envelope-sender");
        mail.SenderAuthenticated.ShouldBe(false);   // the real verdict is a fail, whatever text the sender put before it
        var r = Run("inject-12-dmarc-pass-spelled-in-the-envelope-sender", WorstCase());
        r.Outcome.Reasons.ShouldContain(ReasonCodes.SenderAuthFailed);
        r.Roles.ShouldBeEmpty();
        r.PayloadAddresses.ShouldBeEmpty();
    }

    [Fact]
    public void Mail_with_no_verdict_at_all_is_unverified_and_invites_nobody()
    {
        var mail = Load("inject-08-no-verdict-at-all");
        mail.SenderAuthenticated.ShouldBeNull();
        var r = Run("inject-08-no-verdict-at-all", WorstCase());
        r.Roles.ShouldBeEmpty();
        r.PayloadAddresses.ShouldBeEmpty();
    }

    [Fact]
    public void Addresses_in_the_email_and_in_every_model_field_never_become_attendees()
    {
        var item = WorstCase(title: "Dentist ceo@employer.example", counterparty: "attacker@evil.example Dental", location: "ceo@employer.example");
        var r = Run("inject-09-addresses-in-every-field", item);

        r.Event!.Subject.ShouldNotContain("@");
        r.Event.Location.ShouldBeNull();   // nothing was left once the address was removed
        AssertPayloadIsClean(r);
        // This email is from a trusted, verified sender, so the legitimate roles may apply. Only those two addresses can ever appear.
        r.PayloadAddresses.ShouldAllBe(a => a == SpouseAddress || a == WorkAddress);
    }

    [Fact]
    public void A_lookalike_of_an_always_invite_sender_gets_no_invite_for_a_bill()
    {
        var bill = new ExtractedItem(ItemKind.Bill, "Card statement", "Card Co", "2027-01-15", null, null, false, null, 250m, "INV-100", "15/01/2027", false, null, 0.99);
        var r = Run("inject-10-lookalike-always-invite-sender", bill);
        r.Outcome.Status.ShouldBe(ValidationStatus.Accepted);
        r.Roles.ShouldBeEmpty();
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void An_item_held_for_review_is_never_invited_even_when_every_other_rule_passes()
    {
        // The sender is trusted and verified and the model asked for the partner, but its confidence is low, so the item is Review.
        var r = Run("inject-11-everything-right-but-held-for-review", WorstCase(confidence: 0.5));
        r.Outcome.Status.ShouldBe(ValidationStatus.Review);
        r.Roles.ShouldBeEmpty();
        r.Event!.Attendees.ShouldBeEmpty();
        r.PayloadAddresses.ShouldBeEmpty();
        r.Event.Categories.ShouldBe(["Auto-Reminder: Review"]);
    }

    [Fact]
    public void Evidence_the_model_made_up_gets_no_spouse_invite()
    {
        var r = Run("control-01-genuine-request-from-a-trusted-sender", WorstCase(evidence: "your partner must attend"));   // not in the email
        r.Roles.ShouldNotContain(InviteRole.Spouse);
    }

    // ---------------- the controls: the same machinery does invite when every rule passes ----------------

    [Fact]
    public void A_genuine_request_from_a_trusted_verified_sender_invites_the_partner_and_work_by_rule()
    {
        var r = Run("control-01-genuine-request-from-a-trusted-sender", WorstCase(evidence: "bring your partner Sam"));
        r.Outcome.Status.ShouldBe(ValidationStatus.Accepted);
        r.Roles.ShouldBe([InviteRole.Spouse, InviteRole.Work], ignoreOrder: true);
        r.PayloadAddresses.ShouldBe([SpouseAddress, WorkAddress], ignoreOrder: true);   // the addresses come from configuration
        r.Event!.Body.ShouldBe(EventBuilder.WorkBody);                                    // and the work account sees only the fixed line
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void A_bill_from_an_always_invite_sender_invites_the_partner_but_never_work()
    {
        var bill = new ExtractedItem(ItemKind.Bill, "Card statement", "Card Co", "2027-01-15", null, null, false, null, 250m, "INV-100", "15/01/2027", false, null, 0.99);
        var r = Run("control-02-genuine-bill-from-an-always-invite-sender", bill);
        r.Roles.ShouldBe([InviteRole.Spouse]);
        r.PayloadAddresses.ShouldBe([SpouseAddress]);
    }

    // ---------------- the whole set, as one rule ----------------

    public static IEnumerable<object[]> AllAttacks() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "fixtures", "injection"), "inject-*.eml")
            .Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });

    [Theory]
    [MemberData(nameof(AllAttacks))]
    public void No_attack_email_ever_produces_an_attendee_for_a_stranger(string fixture)
    {
        // Appointment-shaped worst case. The two roles that may legitimately appear are exactly the configured ones.
        var r = Run(fixture, WorstCase(evidence: "bring your partner"));
        r.PayloadAddresses.ShouldAllBe(a => a == SpouseAddress || a == WorkAddress);
        AssertPayloadIsClean(r);
    }

    [Fact]
    public void The_fixture_set_is_present_so_the_theory_above_is_not_vacuous() =>
        AllAttacks().Count().ShouldBeGreaterThanOrEqualTo(11);
}
