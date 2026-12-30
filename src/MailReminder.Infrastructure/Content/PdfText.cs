using UglyToad.PdfPig;

namespace MailReminder.Infrastructure.Content;

/// <summary>Text from a PDF's text layer. An image-only (scanned) PDF has none, so when an OCR reader is given it is read that way instead.</summary>
public static class PdfText
{
    public const int MaxPages = 20;

    /// <summary>Fewer visible characters than this means the PDF has no real text layer (a stray page number, say).</summary>
    public const int MinTextLayerChars = 20;

    public static string Extract(byte[] pdf, IPdfOcr? ocr = null)
    {
        var (layer, parsed) = ExtractTextLayer(pdf);
        // A file PdfPig could not open (corrupt, truncated, password protected) is not a scan: no child process is started for it.
        if (ocr is null || !parsed || layer.Count(c => !char.IsWhiteSpace(c)) >= MinTextLayerChars) return layer;
        try
        {
            var scanned = ocr.Extract(pdf);
            return scanned.Length > layer.Length ? scanned : layer;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return layer;   // OCR is a bonus: its failure never fails the message
        }
    }

    private static (string Text, bool Parsed) ExtractTextLayer(byte[] pdf)
    {
        try
        {
            using var doc = PdfDocument.Open(pdf);
            var pages = new List<string>();
            foreach (var page in doc.GetPages().Take(MaxPages))
                pages.Add(page.Text);
            return (string.Join("\n", pages).Trim(), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Corrupt, encrypted or unsupported file: treated as "no text", never fatal for the message.
            return ("", false);
        }
    }
}
