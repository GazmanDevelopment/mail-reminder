using System.ComponentModel.DataAnnotations;
using static MailReminder.Core.Tests.Harness;

namespace MailReminder.Core.Tests;

public class SenderDomainTests
{
    [Theory]
    [InlineData("billing@Energy.Example", "energy.example")]
    [InlineData("Name <a@b.example>", "b.example")]
    [InlineData("a@b@c.example", "c.example")]
    [InlineData("a@sub-domain.example.com", "sub-domain.example.com")]
    public void The_domain_is_lower_cased_and_stripped_to_safe_characters(string address, string expected) =>
        SenderDomains.Of(address).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("a@")]
    [InlineData("a@<>\"'")]
    public void No_usable_domain_is_null(string? address) => SenderDomains.Of(address).ShouldBeNull();

    [Fact]
    public void An_absurdly_long_domain_is_dropped() => SenderDomains.Of("a@" + new string('x', 101) + ".example").ShouldBeNull();

    [Fact]
    public void Only_the_domain_is_kept_never_the_local_part() => SenderDomains.Of("jane.citizen@bank.example")!.ShouldNotContain("jane");
}

public class MessageStatusTests
{
    private static MessageLogRow Row(MessageOutcome outcome, int? waiting, params ValidationStatus[] items) =>
        new("a", "m", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, outcome, 0, null,
            [.. items.Select(v => new MessageLogItem("bill", "x", null, null, v))], waiting);

    [Theory]
    [InlineData(MessageOutcome.Written, StatusGroup.EventCreated)]
    [InlineData(MessageOutcome.Shadow, StatusGroup.Shadow)]
    [InlineData(MessageOutcome.NoItems, StatusGroup.NothingToDo)]
    [InlineData(MessageOutcome.SkippedFilter, StatusGroup.NothingToDo)]
    [InlineData(MessageOutcome.SkippedNativeInvite, StatusGroup.NothingToDo)]
    [InlineData(MessageOutcome.Review, StatusGroup.NeedsYou)]
    [InlineData(MessageOutcome.Rejected, StatusGroup.NeedsYou)]
    [InlineData(MessageOutcome.Error, StatusGroup.Failed)]
    public void Every_outcome_has_a_group(MessageOutcome outcome, StatusGroup group) => MessageStatus.Group(outcome).ShouldBe(group);

    [Fact]
    public void Every_outcome_has_a_label_and_a_group_so_a_new_outcome_cannot_be_forgotten()
    {
        foreach (var o in Enum.GetValues<MessageOutcome>())
        {
            MessageStatus.Label(o, 0).ShouldNotBeNullOrWhiteSpace();
            Enum.IsDefined(MessageStatus.Group(o)).ShouldBeTrue();
        }
    }

    [Fact]
    public void A_failure_that_used_up_its_attempts_is_labelled_parked() =>
        MessageStatus.Label(MessageOutcome.Error, ProcessedMessage.MaxAttempts).ShouldContain("Parked");

    [Fact]
    public void An_event_from_everything_it_found_is_safe_to_archive()
    {
        MessageStatus.Advice(Row(MessageOutcome.Written, 0, ValidationStatus.Accepted)).ShouldBe(ArchiveAdvice.Safe);
        MessageStatus.Advice(Row(MessageOutcome.SkippedNativeInvite, null)).ShouldBe(ArchiveAdvice.Safe);   // Outlook handles a native invite itself
    }

    [Fact]
    public void A_written_message_with_an_item_held_back_is_kept()
    {
        MessageStatus.Advice(Row(MessageOutcome.Written, 1, ValidationStatus.Accepted, ValidationStatus.Review)).ShouldBe(ArchiveAdvice.Keep);
        MessageStatus.Advice(Row(MessageOutcome.Written, null, ValidationStatus.Accepted, ValidationStatus.Rejected)).ShouldBe(ArchiveAdvice.Keep);   // no saved count: the item rows decide
    }

    [Fact]
    public void The_saved_count_still_protects_a_message_whose_item_rows_were_purged_by_retention()
    {
        // Retention deletes extraction rows after 90 days but keeps the message for a year, so Items is empty by then.
        MessageStatus.Advice(Row(MessageOutcome.Written, 1)).ShouldBe(ArchiveAdvice.Keep);
        MessageStatus.Advice(Row(MessageOutcome.Written, 0)).ShouldBe(ArchiveAdvice.Safe);
    }

    [Fact]
    public void A_written_message_with_no_saved_count_and_no_item_rows_is_unknown_and_so_kept() =>
        MessageStatus.Advice(Row(MessageOutcome.Written, null)).ShouldBe(ArchiveAdvice.Keep);

    [Theory]
    [InlineData(MessageOutcome.NoItems)]
    [InlineData(MessageOutcome.SkippedFilter)]
    public void Mail_the_app_found_nothing_in_or_never_read_needs_a_glance_first(MessageOutcome outcome) =>
        MessageStatus.Advice(Row(outcome, 0)).ShouldBe(ArchiveAdvice.CheckFirst);

    [Theory]
    [InlineData(MessageOutcome.Shadow)]   // no event exists yet in shadow mode
    [InlineData(MessageOutcome.Review)]
    [InlineData(MessageOutcome.Rejected)]
    [InlineData(MessageOutcome.Error)]
    public void Anything_unfinished_or_waiting_on_you_is_kept(MessageOutcome outcome) =>
        MessageStatus.Advice(Row(outcome, 0, ValidationStatus.Accepted)).ShouldBe(ArchiveAdvice.Keep);

    [Fact]
    public void Every_outcome_has_advice()
    {
        foreach (var o in Enum.GetValues<MessageOutcome>()) Enum.IsDefined(MessageStatus.Advice(Row(o, 0))).ShouldBeTrue();
    }
}

public class WebOptionsTests
{
    private static List<ValidationResult> Check(WebOptions o)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(o, new ValidationContext(o), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void The_page_is_off_by_default_on_port_8088_with_the_secret_in_a_file()
    {
        var o = new WebOptions();
        o.Enabled.ShouldBeFalse();
        o.Port.ShouldBe(8088);
        o.PassphraseSecret.ShouldBe("web-passphrase");
        Check(o).ShouldBeEmpty();
    }

    [Fact]
    public void The_defaults_are_valid_when_switched_on() => Check(new WebOptions { Enabled = true }).ShouldBeEmpty();

    [Theory]
    [InlineData("Port", 0)]
    [InlineData("Port", 70000)]
    [InlineData("PageSize", 5)]
    [InlineData("PageSize", 1000)]
    [InlineData("DefaultDays", 0)]
    [InlineData("DefaultDays", 400)]
    [InlineData("SessionHours", 0)]
    [InlineData("SessionHours", 1000)]
    [InlineData("MaxFailures", 1)]
    [InlineData("MaxFailures", 500)]
    [InlineData("LockoutMinutes", 0)]
    public void Out_of_range_numbers_are_refused(string name, int value)
    {
        var o = new WebOptions { Enabled = true };
        typeof(WebOptions).GetProperty(name)!.SetValue(o, value);
        Check(o).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("a/b")]
    [InlineData(".hidden")]
    [InlineData("")]
    [InlineData("with space")]
    public void The_secret_name_must_be_a_plain_file_name(string name) =>
        Check(new WebOptions { Enabled = true, PassphraseSecret = name }).ShouldNotBeEmpty();

    [Fact]
    public void The_listen_address_must_be_an_ip_address() =>
        Check(new WebOptions { Enabled = true, ListenAddress = "not-an-ip" }).ShouldNotBeEmpty();

    [Fact]
    public void A_page_that_is_off_is_not_validated_so_a_stray_value_cannot_stop_the_app() =>
        Check(new WebOptions { Enabled = false, Port = 0 }).ShouldBeEmpty();
}

public class MessageSenderDomainPipelineTests
{
    private static async Task<MessageCommit> Run(Harness h, MailItem mail) =>
        await h.Pipeline.ProcessAsync(mail, new PipelineState(true), 0, default);

    [Fact]
    public async Task Every_outcome_carries_only_the_sender_domain()
    {
        using var h = new Harness();
        var bill = await Run(h, Msg("m1", from: "Billing@Energy.Example"));
        bill.SenderDomain.ShouldBe("energy.example");

        var invite = await Run(h, Msg("m2", calendar: true, from: "someone@invites.example"));
        invite.Message.Outcome.ShouldBe(MessageOutcome.SkippedNativeInvite);
        invite.SenderDomain.ShouldBe("invites.example");

        foreach (var c in new[] { bill, invite })
            (c.SenderDomain ?? "").ShouldNotContain("@");
    }
}
