using MimeKit;
using MsgReader.Outlook;

namespace MailReminder.Infrastructure.Content;

/// <summary>Loads a corpus file (.eml via MimeKit, Outlook .msg via MsgReader) into a <see cref="MailItem"/>.</summary>
public static class MailFileLoader
{
    public const string CorpusAccount = "corpus";

    static MailFileLoader()
    {
        // Outlook .msg files store text in legacy code pages (Windows-1252 and friends), which .NET does not enable by default.
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    public static MailItem Load(string path, IPdfOcr? ocr = null)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".eml" => LoadEml(path, ocr),
            ".msg" => LoadMsg(path, ocr),
            _ => throw new NotSupportedException($"Unsupported mail file type '{ext}'. Use .eml or .msg."),
        };
    }

    public static bool IsMailFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".eml" or ".msg";

    // ---------------- .eml ----------------

    public static MailItem LoadEml(string path, IPdfOcr? ocr = null)
    {
        using var stream = File.OpenRead(path);
        return FromMime(MimeMessage.Load(stream), Path.GetFileName(path), File.GetLastWriteTimeUtc(path), ocr: ocr);
    }

    public static MailItem FromMime(MimeMessage message, string messageId, DateTime fallbackReceivedUtc,
        string accountId = CorpusAccount, string sourceKind = "eml", string? trustedAuthservId = null, IPdfOcr? ocr = null)
    {
        ocr = ocr?.ForMessage();   // one budget of scanned files per message
        var text = message.TextBody;
        if (string.IsNullOrWhiteSpace(text)) text = HtmlToText.Convert(message.HtmlBody);

        var attachments = new List<AttachmentText>();
        var hasCalendar = false;
        foreach (var part in message.BodyParts)
        {
            var type = part.ContentType.MimeType.ToLowerInvariant();
            var fileName = part.ContentDisposition?.FileName ?? part.ContentType.Name;
            if (type is "text/calendar" or "application/ics" || (fileName?.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                hasCalendar = true;
                continue;
            }
            if (part is MimePart mp && IsPdf(type, fileName))
            {
                using var ms = new MemoryStream();
                mp.Content?.DecodeTo(ms);
                var pdfText = PdfText.Extract(ms.ToArray(), ocr);
                if (pdfText.Length > 0) attachments.Add(new AttachmentText(fileName ?? "attachment.pdf", pdfText));
            }
        }

        var from = message.From.Mailboxes.FirstOrDefault();
        var received = message.Date == DateTimeOffset.MinValue ? new DateTimeOffset(fallbackReceivedUtc, TimeSpan.Zero) : message.Date;
        // Only the topmost Authentication-Results header is the receiving server's own. Corpus files have none, so the verdict is unknown.
        var auth = trustedAuthservId is null && sourceKind == "eml"
            ? (bool?)null
            : AuthenticationResults.FromTopmost(
                message.Headers.Where(h => h.Field.Equals("Authentication-Results", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value),
                trustedAuthservId, from?.Address);
        return new MailItem(accountId, sourceKind, messageId, received,
            from?.Address ?? "", string.IsNullOrWhiteSpace(from?.Name) ? null : from!.Name,
            message.Subject ?? "", text ?? "", attachments, hasCalendar, auth);
    }

    // ---------------- .msg ----------------

    public static MailItem LoadMsg(string path, IPdfOcr? ocr = null)
    {
        ocr = ocr?.ForMessage();
        using var msg = new Storage.Message(path, FileAccess.Read);
        var text = msg.BodyText;
        if (string.IsNullOrWhiteSpace(text)) text = HtmlToText.Convert(msg.BodyHtml);

        var attachments = new List<AttachmentText>();
        var hasCalendar = IsMeetingType(msg.Type.ToString());
        foreach (var obj in msg.Attachments)
        {
            if (obj is not Storage.Attachment a) continue;
            var name = a.FileName ?? "";
            if (name.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) || (a.MimeType?.Contains("calendar", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                hasCalendar = true;
                continue;
            }
            if (IsPdf(a.MimeType?.ToLowerInvariant() ?? "", name) && a.Data is { Length: > 0 } data)
            {
                var pdfText = PdfText.Extract(data, ocr);
                if (pdfText.Length > 0) attachments.Add(new AttachmentText(name, pdfText));
            }
        }

        var received = msg.ReceivedOn ?? msg.SentOn ?? File.GetLastWriteTimeUtc(path);
        var address = SmtpAddress(msg);
        return new MailItem(CorpusAccount, "msg", Path.GetFileName(path),
            received,
            address, string.IsNullOrWhiteSpace(msg.Sender?.DisplayName) ? null : msg.Sender!.DisplayName,
            msg.Subject ?? "", text ?? "", attachments, hasCalendar);
    }

    /// <summary>
    /// Internal Exchange senders appear as X.500 paths (/O=...). Prefer an SMTP address from the transport
    /// headers or the sender fields; otherwise return what we have.
    /// </summary>
    internal static string SmtpAddress(Storage.Message msg)
    {
        var email = msg.Sender?.Email?.Trim() ?? "";
        if (email.Contains('@') && !email.StartsWith("/", StringComparison.Ordinal)) return email;

        var headerFrom = msg.Headers?.From?.Address;
        if (!string.IsNullOrWhiteSpace(headerFrom) && headerFrom.Contains('@')) return headerFrom;

        var raw = msg.Sender?.Raw ?? "";
        var m = System.Text.RegularExpressions.Regex.Match(raw, @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}");
        return m.Success ? m.Value : email;
    }

    internal static bool IsMeetingType(string messageType) =>
        messageType.Contains("Appointment", StringComparison.OrdinalIgnoreCase)
        || messageType.Contains("Meeting", StringComparison.OrdinalIgnoreCase);

    private static bool IsPdf(string mimeType, string? fileName) =>
        mimeType == "application/pdf" || (fileName?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ?? false);
}
