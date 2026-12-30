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
/// <remarks>
/// The receiving server copies text the sender controls into its header (the envelope sender, the DKIM domain and selector, and
/// comments that repeat them), and it does so BEFORE its own dmarc result. A search for "dmarc=pass" anywhere in the header can
/// therefore be fooled by an envelope sender such as <c>a.dmarc=pass@attacker.example</c> while the real verdict is a fail. So the
/// header is parsed by its structure instead: result items split on ';' outside comments and quoted strings, and the method is
/// only the first token of an item. Every dmarc item has to pass, and the verdict can be tied to the From domain.
/// </remarks>
public static class AuthenticationResults
{
    /// <summary>
    /// The verdict from the receiving server's own header. Only the TOPMOST Authentication-Results header is used: every server
    /// that handles a message adds its header above the existing ones, so the top one is the final receiver's, while a sender can
    /// plant extra headers further down claiming "dmarc=pass". When <paramref name="trustedAuthservId"/> is given, the top header
    /// must also name that authentication server (for example "mx.google.com"), otherwise the answer is "unknown". When
    /// <paramref name="fromAddress"/> is given, a pass counts only if the dmarc item's <c>header.from</c> is that address's domain.
    /// </summary>
    public static bool? FromTopmost(IEnumerable<string> headerValuesTopFirst, string? trustedAuthservId = null, string? fromAddress = null)
    {
        var top = headerValuesTopFirst.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(top)) return null;
        if (trustedAuthservId is not null)
        {
            var id = Items(top).FirstOrDefault()?.Trim().Split(' ', '\t', '\r', '\n')[0];
            if (!string.Equals(id, trustedAuthservId, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return Verdict(top, fromAddress is null ? null : DomainOf(fromAddress), bindToDomain: fromAddress is not null);
    }

    /// <summary>true = DMARC passed, false = DMARC failed, null = no usable result (not checked, forwarded, or neither).</summary>
    public static bool? Parse(IEnumerable<string> headerValues)
    {
        bool? result = null;
        foreach (var value in headerValues)
        {
            var v = Verdict(value, null, bindToDomain: false);
            if (v == false) return false;
            if (v == true) result = true;
        }
        return result;
    }

    private static bool? Verdict(string header, string? fromDomain, bool bindToDomain)
    {
        var items = Items(header);
        var sawPass = false;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i].Trim();
            var eq = item.IndexOf('=');
            if (eq <= 0) continue;                                    // the authserv-id (and its version), or junk
            var head = item[..eq];
            if (head.Any(char.IsWhiteSpace)) continue;                // "mx.example 1" is the server id, not a method
            if (!head.Equals("dmarc", StringComparison.OrdinalIgnoreCase)) continue;

            var rest = item[(eq + 1)..].TrimStart();
            var end = 0;
            while (end < rest.Length && char.IsLetter(rest[end])) end++;
            var result = rest[..end].ToLowerInvariant();
            if (result == "fail") return false;                       // a planted pass can never outvote a real fail
            if (result != "pass") return null;                        // none, temperror, policy...: not a pass, and nothing else counts
            if (bindToDomain && !FromMatches(rest[end..], fromDomain)) return null;
            sawPass = true;
        }
        return sawPass ? true : null;
    }

    private static bool FromMatches(string properties, string? fromDomain)
    {
        if (string.IsNullOrEmpty(fromDomain)) return false;
        foreach (var token in properties.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            if (token.StartsWith("header.from=", StringComparison.OrdinalIgnoreCase))
                return string.Equals(token["header.from=".Length..].Trim('"'), fromDomain, StringComparison.OrdinalIgnoreCase);
        return false;                                                 // no header.from: the verdict is not tied to this sender
    }

    private static string? DomainOf(string address)
    {
        var at = address.LastIndexOf('@');
        return at < 0 || at == address.Length - 1 ? null : address[(at + 1)..].Trim().ToLowerInvariant();
    }

    /// <summary>Splits on ';' outside comments "( )" and quoted strings. Comments are dropped and quoted text is blanked, so nothing
    /// the sender put inside them can look like a method or a property.</summary>
    private static List<string> Items(string header)
    {
        var items = new List<string>();
        var cur = new System.Text.StringBuilder();
        var depth = 0;
        var quoted = false;
        for (var i = 0; i < header.Length; i++)
        {
            var c = header[i];
            if (c == '\\' && (depth > 0 || quoted)) { i++; continue; }
            if (quoted) { if (c == '"') { quoted = false; cur.Append("\"\""); } continue; }
            if (depth > 0) { if (c == '(') depth++; else if (c == ')') depth--; continue; }
            switch (c)
            {
                case '(': depth++; break;
                case '"': quoted = true; break;
                case ';': items.Add(cur.ToString()); cur.Clear(); break;
                default: cur.Append(c); break;
            }
        }
        items.Add(cur.ToString());
        return items;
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
