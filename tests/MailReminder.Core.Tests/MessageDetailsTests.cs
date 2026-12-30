using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class MessageDetailsTests
{
    [Theory]
    [InlineData("Your booking is confirmed", "Your booking is confirmed")]
    [InlineData("  spaced   out \t subject  ", "spaced out subject")]
    [InlineData("two\r\nlines\nhere", "two lines here")]
    [InlineData("a\u0000b\u0007c", "abc")]                              // control characters are dropped
    [InlineData("pay \u202Etxt.exe", "pay txt.exe")]                      // a right-to-left override cannot reverse what follows
    [InlineData("zero\u200Bwidth\u200Dspace", "zerowidthspace")]          // zero-width characters are dropped
    [InlineData("Dinner \U0001F37D at 6", "Dinner \U0001F37D at 6")]       // an emoji survives
    [InlineData("tab\u2028and\u2029separators", "tab and separators")]
    public void Subjects_are_cleaned(string raw, string expected) => MessageDetails.Subject(raw).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B\u202E")]
    [InlineData("\r\n\t")]
    public void Nothing_left_after_cleaning_is_null(string? raw) => MessageDetails.Subject(raw).ShouldBeNull();

    [Fact]
    public void A_long_subject_is_cut_with_an_ellipsis_and_never_through_an_emoji()
    {
        var s = MessageDetails.Subject(new string('a', 500))!;
        s.Length.ShouldBe(MessageDetails.MaxSubject + 1);
        s.ShouldEndWith("…");

        var emoji = MessageDetails.Subject(new string('a', MessageDetails.MaxSubject - 1) + "\U0001F37D tail")!;   // the emoji straddles the limit
        emoji.ShouldEndWith("…");
        emoji.ShouldNotContain("\uD83C");   // no lone half of the pair
        emoji.Length.ShouldBeLessThanOrEqualTo(MessageDetails.MaxSubject + 1);
    }

    [Theory]
    [InlineData("Bright Dental", "reception@dentist.example", "Bright Dental <reception@dentist.example>")]
    [InlineData(null, "reception@dentist.example", "reception@dentist.example")]
    [InlineData("", "reception@dentist.example", "reception@dentist.example")]
    [InlineData("Reception@Dentist.Example", "reception@dentist.example", "reception@dentist.example")]   // the name is just the address
    [InlineData("Bright Dental", null, "Bright Dental")]
    [InlineData("Bright\r\nDental \u202E", "a@b.example", "Bright Dental <a@b.example>")]
    [InlineData("billing@mybank.com.au", "x@evil.example", "x@evil.example")]            // a name made to look like an address is dropped
    [InlineData("Your Bank (billing@mybank.com.au)", "x@evil.example", "x@evil.example")]
    public void Senders_read_as_name_then_address(string? name, string? address, string expected) =>
        MessageDetails.Sender(name, address).ShouldBe(expected);

    [Fact] public void No_name_and_no_address_is_null() => MessageDetails.Sender(null, "  ").ShouldBeNull();

    [Fact]
    public void A_very_long_name_and_address_are_each_cut()
    {
        var s = MessageDetails.Sender(new string('n', 200), new string('a', 300) + "@x.example")!;
        s.Length.ShouldBeLessThan(MessageDetails.MaxName + MessageDetails.MaxAddress + 10);
    }

    [Fact]
    public void A_commit_takes_its_domain_sender_and_subject_from_the_message()
    {
        var mail = Mail(subject: "Your booking\r\nis confirmed", from: "Hello@Dinner.Example", fromName: "Dinner Co");
        var commit = new MessageCommit(new ProcessedMessage("acct", "msg-1", MessageOutcome.NoItems, 0, null), mail.ReceivedAt, []).WithDetailsFrom(mail);

        commit.SenderDomain.ShouldBe("dinner.example");
        commit.SenderDisplay.ShouldBe("Dinner Co <Hello@Dinner.Example>");
        commit.Subject.ShouldBe("Your booking is confirmed");
    }
}
