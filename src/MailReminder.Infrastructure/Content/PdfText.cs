using UglyToad.PdfPig;

namespace MailReminder.Infrastructure.Content;

/// <summary>Text from a PDF's text layer. Image-only (scanned) PDFs give an empty string; OCR is phase 7.</summary>
public static class PdfText
{
    public const int MaxPages = 20;

    public static string Extract(byte[] pdf)
    {
        try
        {
            using var doc = PdfDocument.Open(pdf);
            var pages = new List<string>();
            foreach (var page in doc.GetPages().Take(MaxPages))
                pages.Add(page.Text);
            return string.Join("\n", pages).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Corrupt, encrypted or unsupported file: treated as "no text", never fatal for the message.
            return "";
        }
    }
}
