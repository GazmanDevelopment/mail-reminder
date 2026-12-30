using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailReminder.Infrastructure.Content;

/// <summary>Turns an HTML email into plain text. Links keep their text but lose the URL; scripts and styles are dropped.</summary>
public static partial class HtmlToText
{
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "head", "title", "noscript", "template" };
    private static readonly HashSet<string> Block = new(StringComparer.OrdinalIgnoreCase)
        { "p", "div", "br", "tr", "li", "ul", "ol", "table", "h1", "h2", "h3", "h4", "h5", "h6", "section", "article", "header", "footer", "blockquote", "hr", "pre" };

    public static string Convert(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var sb = new StringBuilder();
        Walk(doc.DocumentNode, sb);

        var text = sb.ToString().Replace(' ', ' ');
        text = Spaces().Replace(text, " ");
        text = SpacesAroundNewline().Replace(text, "\n");
        text = ManyNewlines().Replace(text, "\n\n");
        return text.Trim();
    }

    private static void Walk(HtmlNode node, StringBuilder sb)
    {
        switch (node.NodeType)
        {
            case HtmlNodeType.Comment:
                return;
            case HtmlNodeType.Text:
                sb.Append(HtmlEntity.DeEntitize(node.InnerText));
                return;
        }

        var name = node.Name;
        if (Skip.Contains(name)) return;
        var isBlock = Block.Contains(name);
        if (isBlock) sb.Append('\n');
        foreach (var child in node.ChildNodes)
        {
            Walk(child, sb);
            if (child.Name is "td" or "th") sb.Append(" | ");   // keep table cells apart
        }
        if (isBlock) sb.Append('\n');
    }

    [GeneratedRegex(@"[ \t\f\v\r]+")] private static partial Regex Spaces();
    [GeneratedRegex(@" ?\n ?")] private static partial Regex SpacesAroundNewline();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex ManyNewlines();
}
