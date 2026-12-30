using MailReminder.Infrastructure.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MailReminder.Infrastructure.Tests;

public class HtmlToTextTests
{
    [Fact]
    public void Drops_scripts_styles_head_and_comments()
    {
        var t = HtmlToText.Convert("<html><head><title>T</title><style>p{color:red}</style></head><body><!-- hidden --><script>alert(1)</script><p>Hello</p></body></html>");
        t.ShouldBe("Hello");
    }

    [Fact]
    public void Keeps_link_text_and_drops_the_url()
    {
        var t = HtmlToText.Convert("<p>See <a href=\"https://evil.example/x\">your booking</a> now</p>");
        t.ShouldBe("See your booking now");
        t.ShouldNotContain("evil");
    }

    [Fact]
    public void Puts_blocks_and_breaks_on_new_lines()
    {
        HtmlToText.Convert("<div>One</div><div>Two<br>Three</div><ul><li>Four</li><li>Five</li></ul>")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["One", "Two", "Three", "Four", "Five"]);
    }

    [Fact]
    public void Keeps_table_cells_apart_and_rows_on_separate_lines()
    {
        var t = HtmlToText.Convert("<table><tr><td>When</td><td>Tuesday 2nd February 2027 at 4:45 PM</td></tr><tr><td>Where</td><td>Level 2</td></tr></table>");
        var lines = t.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        lines[0].ShouldStartWith("When | Tuesday 2nd February 2027 at 4:45 PM");
        lines[1].ShouldStartWith("Where | Level 2");
    }

    [Fact]
    public void Decodes_entities_and_non_breaking_spaces() =>
        HtmlToText.Convert("<p>Fish &amp; chips&nbsp;$5 &lt;now&gt; &#169;</p>").ShouldBe("Fish & chips $5 <now> ©");

    [Fact]
    public void Collapses_runs_of_whitespace_and_blank_lines() =>
        HtmlToText.Convert("<p>a    b</p>\n\n\n<p>\t c  </p>").ShouldBe("a b\n\nc");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_input_gives_empty_text(string? html) => HtmlToText.Convert(html).ShouldBe("");

    [Fact]
    public void Plain_text_passes_through() => HtmlToText.Convert("just words").ShouldBe("just words");
}

public class PdfTextTests
{
    private static byte[] MakePdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(595, 842);
            page.AddText(text, 12, new PdfPoint(40, 780), font);
        }
        return builder.Build();
    }

    [Fact]
    public void Reads_the_text_layer() =>
        PdfText.Extract(MakePdf("Amount due 123.45 by 15 January 2027")).ShouldContain("Amount due 123.45 by 15 January 2027");

    [Fact]
    public void Joins_pages_in_order()
    {
        var t = PdfText.Extract(MakePdf("First page", "Second page"));
        t.IndexOf("First page", StringComparison.Ordinal).ShouldBeLessThan(t.IndexOf("Second page", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pdf_with_no_text_gives_empty_text() => PdfText.Extract(MakePdf("")).ShouldBe("");

    [Theory]
    [InlineData("not a pdf")]
    [InlineData("")]
    public void Corrupt_input_gives_empty_text_and_does_not_throw(string junk) =>
        PdfText.Extract(System.Text.Encoding.UTF8.GetBytes(junk)).ShouldBe("");
}
