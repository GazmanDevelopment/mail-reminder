namespace MailReminder.Core;

/// <summary>Keeps CLI output free of email bodies: only a short window around the date words is ever printed.</summary>
public static class Redaction
{
    public const int MaxExcerpt = 200;

    /// <summary>At most <paramref name="max"/> characters of <paramref name="text"/> centred on <paramref name="needle"/>, whitespace collapsed.</summary>
    public static string ExcerptAround(string text, string? needle, int max = MaxExcerpt)
    {
        var flat = TextNormaliser.Collapse(text);
        var n = TextNormaliser.Collapse(needle);
        if (n.Length > max) n = n[..max];   // model-supplied text: never print more than the limit
        if (n.Length == 0) return "(no date text)";
        var at = flat.IndexOf(n, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return "(date text not found in source)";

        var window = max;
        var start = Math.Clamp(at - (window - n.Length) / 2, 0, Math.Max(0, flat.Length - window));
        var len = Math.Min(window, flat.Length - start);
        var s = flat.Substring(start, len);
        return (start > 0 ? "..." : "") + s + (start + len < flat.Length ? "..." : "");
    }
}
