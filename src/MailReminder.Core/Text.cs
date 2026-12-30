using System.Text;
using System.Text.RegularExpressions;

namespace MailReminder.Core;

public static class TextNormaliser
{
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Collapses whitespace runs to single spaces and trims.</summary>
    public static string Collapse(string? s) => s is null ? "" : Whitespace.Replace(s, " ").Trim();

    /// <summary>Whitespace-normalised, case-insensitive containment.</summary>
    public static bool ContainsNormalised(string haystack, string? needle)
    {
        var n = Collapse(needle);
        return n.Length > 0 && Collapse(haystack).Contains(n, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The email content after the character budget is applied: body first, then attachments.</summary>
public sealed record CutSource(string Body, IReadOnlyList<AttachmentText> Attachments, bool Truncated);

/// <summary>Builds the text the model sees, and the text every "found in source" check runs against.</summary>
public static class SourceText
{
    /// <summary>
    /// Applies the budget to body then attachments (each attachment preceded by one separator character),
    /// so the extractor prompt and the validator always see exactly the same text.
    /// </summary>
    public static CutSource Cut(MailItem mail, int maxChars)
    {
        var starts = new List<int>();
        var end = mail.BodyText.Length;
        foreach (var a in mail.Attachments)
        {
            starts.Add(end + 1);
            end += 1 + a.Text.Length;
        }

        var truncated = end > maxChars;
        var cut = Math.Min(end, maxChars);
        var body = mail.BodyText[..Math.Min(mail.BodyText.Length, cut)];

        var attachments = new List<AttachmentText>();
        for (var i = 0; i < mail.Attachments.Count; i++)
        {
            var start = starts[i];
            if (start >= cut) break;   // nothing of this attachment fits
            var a = mail.Attachments[i];
            attachments.Add(new AttachmentText(a.Name, a.Text[..(Math.Min(start + a.Text.Length, cut) - start)]));
        }
        return new CutSource(body, attachments, truncated);
    }

    /// <summary>Subject, then body, then attachments; body+attachments cut at <paramref name="maxChars"/>.</summary>
    public static (string Text, bool Truncated) Build(MailItem mail, int maxChars)
    {
        var cut = Cut(mail, maxChars);
        var sb = new StringBuilder(mail.Subject).Append('\n').Append(cut.Body);
        foreach (var a in cut.Attachments) sb.Append('\n').Append(a.Text);
        return (sb.ToString(), cut.Truncated);
    }

    /// <summary>Everything, uncut.</summary>
    public static string Full(MailItem mail) => Build(mail, int.MaxValue).Text;
}

public static class TextSanitiser
{
    private const string Tlds = "com|net|org|edu|gov|info|biz|io|co|me|app|dev|xyz|online|site|shop|link|club|top|au|nz|uk|us|ca|de|fr|in|cn|ru|ly|to|tv|cc|ws";

    private static readonly Regex MdLink = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+", RegexOptions.Compiled);
    private static readonly Regex Scheme = new(@"\b[a-z][a-z0-9+.\-]*://\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Www = new(@"\bwww\.\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Bare = new(@"\b(?:[a-z0-9](?:[a-z0-9\-]*[a-z0-9])?\.)+(?:" + Tlds + @")\b(?:/\S*)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Control = new(@"\p{C}", RegexOptions.Compiled);

    /// <summary>Strips markup, links, addresses and control characters, then caps the length. Never throws.</summary>
    public static string Clean(string? input, int maxLength)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var s = MdLink.Replace(input, "$1");
        s = Tags.Replace(s, " ");
        s = Email.Replace(s, " ");
        s = Scheme.Replace(s, " ");
        s = Www.Replace(s, " ");
        s = Bare.Replace(s, " ");
        s = Control.Replace(s, " ");
        s = TextNormaliser.Collapse(s);
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd();
        return s;
    }
}
