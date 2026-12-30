namespace MailReminder.Core;

/// <summary>Cheap sender and keyword rules that decide whether a message is worth sending to the model.</summary>
public static class PreFilter
{
    public const int BodyChars = 2000;

    public static bool Passes(MailItem mail, FiltersOptions filters) => Explain(mail, filters).Passes;

    /// <summary>The verdict and the rule behind it. The reason names a rule or a configured keyword, never email text.</summary>
    public static (bool Passes, string Reason) Explain(MailItem mail, FiltersOptions filters)
    {
        // IgnoreSenders wins over everything.
        if (SenderTrust.IsTrusted(mail.FromAddress, filters.IgnoreSenders)) return (false, "the sender is on IgnoreSenders");
        if (SenderTrust.IsTrusted(mail.FromAddress, filters.BillSenders)) return (true, "the sender is on BillSenders");
        if (SenderTrust.IsTrusted(mail.FromAddress, filters.AppointmentSenders)) return (true, "the sender is on AppointmentSenders");

        var head = mail.BodyText.Length > BodyChars ? mail.BodyText[..BodyChars] : mail.BodyText;
        foreach (var k in filters.Keywords)
        {
            if (string.IsNullOrWhiteSpace(k)) continue;
            if (mail.Subject.Contains(k, StringComparison.OrdinalIgnoreCase)) return (true, $"keyword '{k}' is in the subject");
            if (head.Contains(k, StringComparison.OrdinalIgnoreCase)) return (true, $"keyword '{k}' is in the first {BodyChars} characters of the body");
        }
        return (false, $"no keyword in the subject or the first {BodyChars} body characters, and the sender is not on BillSenders or AppointmentSenders");
    }
}

/// <summary>Reads an Authentication-Results header into a single "was the sender genuine" answer.</summary>
public static class AuthenticationResults
{
    /// <summary>
    /// The verdict from the receiving server's own header. Only the TOPMOST Authentication-Results header is used: every server
    /// that handles a message adds its header above the existing ones, so the top one is the final receiver's, while a sender can
    /// plant extra headers further down claiming "dmarc=pass". When <paramref name="trustedAuthservId"/> is given, the top header
    /// must also name that authentication server (for example "mx.google.com"), otherwise the answer is "unknown".
    /// </summary>
    public static bool? FromTopmost(IEnumerable<string> headerValuesTopFirst, string? trustedAuthservId = null)
    {
        var top = headerValuesTopFirst.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(top)) return null;
        if (trustedAuthservId is not null)
        {
            var id = top.Split(';')[0].Trim().Split(' ', '\t', '\r', '\n')[0];
            if (!string.Equals(id, trustedAuthservId, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return Parse([top]);
    }

    /// <summary>true = DMARC passed, false = DMARC failed, null = no usable result (not checked, forwarded, or neither).</summary>
    public static bool? Parse(IEnumerable<string> headerValues)
    {
        bool? result = null;
        foreach (var value in headerValues)
        {
            var dmarc = Token(value, "dmarc");
            if (dmarc is "fail") return false;
            if (dmarc is "pass") result = true;
        }
        return result;
    }

    private static string? Token(string header, string method)
    {
        var key = method + "=";
        var at = 0;
        while ((at = header.IndexOf(key, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var boundary = at == 0 || !(char.IsLetterOrDigit(header[at - 1]) || header[at - 1] == '-');   // "x-dmarc=" is not the dmarc method
            at += key.Length;
            if (!boundary) continue;
            var end = at;
            while (end < header.Length && char.IsLetter(header[end])) end++;
            return header[at..end].ToLowerInvariant();
        }
        return null;
    }
}

/// <summary>A one-line file the worker rewrites every cycle; the container healthcheck reads it.</summary>
public static class Heartbeat
{
    public static void Write(string path, DateTimeOffset now)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, now.ToUniversalTime().ToString("O"));
        File.Move(tmp, path, overwrite: true);
    }

    public static bool IsHealthy(string path, DateTimeOffset now, TimeSpan maxAge, out string reason)
    {
        if (!File.Exists(path)) { reason = "no heartbeat file"; return false; }
        if (!DateTimeOffset.TryParse(File.ReadAllText(path).Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var last))
        { reason = "heartbeat file is unreadable"; return false; }
        var age = now - last;
        if (age > maxAge) { reason = $"last heartbeat {age.TotalMinutes:0} minutes ago (limit {maxAge.TotalMinutes:0})"; return false; }
        reason = "ok";
        return true;
    }
}
