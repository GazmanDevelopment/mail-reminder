using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Infrastructure.Content;

/// <summary>Reads text from the pages of a scanned PDF. Returns an empty string when it cannot.</summary>
public interface IPdfOcr
{
    string Extract(byte[] pdf);

    /// <summary>The reader to use for the attachments of ONE message: it stops after a set number of files, so a message packed with scans cannot hold up the poll.</summary>
    IPdfOcr ForMessage() => this;
}

/// <summary>Passes the first <paramref name="maxFiles"/> files to the real reader and gives no text for the rest.</summary>
public sealed class LimitedOcr(IPdfOcr inner, int maxFiles) : IPdfOcr
{
    private int _used;

    public string Extract(byte[] pdf) => ++_used <= maxFiles ? inner.Extract(pdf) : "";
    public IPdfOcr ForMessage() => this;
}

public sealed record ProcessResult(int ExitCode, string StdOut, bool TimedOut, bool NotFound)
{
    public bool Ok => ExitCode == 0 && !TimedOut && !NotFound;
}

/// <summary>Runs one command line program. Arguments are passed as a list, never through a shell.</summary>
public interface IProcessRunner
{
    ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, int maxOutputChars);
}

public sealed class ProcessRunner : IProcessRunner
{
    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, int maxOutputChars)
    {
        if (timeout < TimeSpan.FromMilliseconds(1)) timeout = TimeSpan.FromMilliseconds(1);   // WaitForExit rejects zero and negative waits
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        psi.Environment["OMP_THREAD_LIMIT"] = "1";   // Tesseract: one thread, so the timeout is about real work

        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException("The process did not start."); }
        catch (Win32Exception) { return new ProcessResult(-1, "", false, NotFound: true); }
        catch (FileNotFoundException) { return new ProcessResult(-1, "", false, NotFound: true); }

        using (process)
        {
            process.StandardInput.Close();
            var output = new StringBuilder();
            var reader = Task.Run(() =>
            {
                try
                {
                    var buffer = new char[4096];
                    int n;
                    while ((n = process.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
                        if (output.Length < maxOutputChars) output.Append(buffer, 0, Math.Min(n, maxOutputChars - output.Length));
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            });
            // Drained and discarded: it could hold file content.
            var errors = Task.Run(() =>
            {
                try { process.StandardError.ReadToEnd(); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            });

            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.WaitForExit(2000);
                Task.WaitAll([reader, errors], TimeSpan.FromSeconds(5));   // the readers end when the pipes close; never dispose under them
                return new ProcessResult(-1, "", TimedOut: true, NotFound: false);
            }
            Task.WaitAll([reader, errors], TimeSpan.FromSeconds(5));
            return new ProcessResult(process.ExitCode, output.ToString(), false, false);
        }
    }
}

/// <summary>
/// OCR with two command line tools: pdftoppm turns the first pages into images, tesseract reads each image. The PDF is written to a
/// private temporary folder that is always deleted. The whole job for one file has one time budget, and any failure means "no text"
/// for that file, never a failed message. Recognised text is as untrusted as any other attachment text and is only ever shown to the extractor.
/// </summary>
public sealed class PdfOcr(IProcessRunner runner, IOptions<OcrOptions> options, ILogger<PdfOcr> log) : IPdfOcr
{
    public const int MaxTextChars = 200_000;
    private const int PageWidthPixels = 1800;   // bounds the size of every page image, whatever the PDF's page size says

    private bool _toolMissingLogged;

    public IPdfOcr ForMessage() => new LimitedOcr(this, options.Value.MaxFilesPerMessage);

    public string Extract(byte[] pdf)
    {
        var o = options.Value;
        if (!o.Enabled || pdf.Length == 0) return "";

        var folder = Path.Combine(Path.GetTempPath(), "mailreminder-ocr-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var input = Path.Combine(folder, "in.pdf");
            File.WriteAllBytes(input, pdf);

            var clock = Stopwatch.StartNew();
            var budget = TimeSpan.FromSeconds(o.TimeoutSeconds);
            TimeSpan Left() => budget - clock.Elapsed;

            var render = runner.Run(o.PdfToPpmPath,
                ["-f", "1", "-l", o.MaxPages.ToString(System.Globalization.CultureInfo.InvariantCulture), "-scale-to-x", PageWidthPixels.ToString(System.Globalization.CultureInfo.InvariantCulture),
                 "-scale-to-y", "-1", "-gray", "-png", input, Path.Combine(folder, "page")], Left(), 0);
            if (!Usable(render, "pdftoppm")) return "";

            var pages = Directory.EnumerateFiles(folder, "page*.png").OrderBy(PageNumber).ThenBy(f => f, StringComparer.Ordinal).Take(o.MaxPages).ToList();
            var text = new StringBuilder();
            foreach (var page in pages)
            {
                if (Left() <= TimeSpan.Zero) { log.LogWarning("OCR ran out of time after {Pages} of {Total} pages", text.Length == 0 ? 0 : pages.IndexOf(page), pages.Count); break; }
                var read = runner.Run(o.TesseractPath, [page, "stdout", "-l", o.Language], Left(), MaxTextChars);
                if (!Usable(read, "tesseract")) break;
                if (text.Length > 0) text.Append('\n');
                text.Append(read.StdOut.Trim());
                if (text.Length >= MaxTextChars) break;
            }
            var result = text.ToString().Trim();
            return result.Length > MaxTextChars ? result[..MaxTextChars] : result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("OCR could not use its temporary folder ({Type})", ex.GetType().Name);
            return "";
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>"page-3.png" and "page-03.png" both give 3, so pages are read in order however pdftoppm pads the number.</summary>
    private static int PageNumber(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    private bool Usable(ProcessResult r, string tool)
    {
        if (r.NotFound)
        {
            if (!_toolMissingLogged) { log.LogWarning("OCR is on but {Tool} is not installed, so scanned PDFs give no text", tool); _toolMissingLogged = true; }
            return false;
        }
        if (r.TimedOut) { log.LogWarning("OCR stopped: {Tool} ran out of time", tool); return false; }
        if (r.ExitCode != 0) { log.LogWarning("OCR stopped: {Tool} failed with exit code {Code}", tool, r.ExitCode); return false; }
        return true;
    }
}
