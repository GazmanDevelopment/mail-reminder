namespace MailReminder.Core.Tests;

public class TextSanitiserTests
{
    [Theory]
    [InlineData("Pay at https://evil.example/pay?x=1 now", "Pay at now")]
    [InlineData("Pay at http://evil.example now", "Pay at now")]
    [InlineData("Visit www.evil.example/login today", "Visit today")]
    [InlineData("Visit evil.com now", "Visit now")]
    [InlineData("Visit pay.evil-site.com.au/x now", "Visit now")]
    [InlineData("Go to ftp://files.example now", "Go to now")]
    public void Strips_links(string input, string expected) => TextSanitiser.Clean(input, 200).ShouldBe(expected);

    [Fact] public void Strips_email_addresses() => TextSanitiser.Clean("Contact bob.smith+x@evil.example today", 200).ShouldBe("Contact today");
    [Fact] public void Strips_html_tags() => TextSanitiser.Clean("<b>Bill</b> <a href=\"x\">due</a>", 200).ShouldBe("Bill due");
    [Fact] public void Keeps_markdown_link_text_only() => TextSanitiser.Clean("[Pay now](https://evil.example)", 200).ShouldBe("Pay now");
    [Fact] public void Replaces_control_characters_and_collapses_whitespace() => TextSanitiser.Clean("A\u0000B\u0007\r\n\tC   D", 200).ShouldBe("A B C D");
    [Fact] public void Trims_after_capping() => TextSanitiser.Clean("abc def ghi", 4).ShouldBe("abc");
    [Fact] public void Caps_length() => TextSanitiser.Clean(new string('a', 300), 120).Length.ShouldBe(120);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Handles_null_and_empty(string? input) => TextSanitiser.Clean(input, 10).ShouldBe("");

    [Theory]
    [InlineData("Origin electricity bill due")]
    [InlineData("Dentist: check-up")]
    [InlineData("Dr. Smith, 12 St. Kilda Rd")]
    public void Leaves_ordinary_text_alone(string input) => TextSanitiser.Clean(input, 200).ShouldBe(input);
}
