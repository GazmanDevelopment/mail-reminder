using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Evaluation;
using MailReminder.Core;

namespace MailReminder.Cli;

public static class TestExtractCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        if (opts.Positional.Count != 1) throw new UsageException("test-extract needs exactly one file path.");
        var path = opts.Positional[0];
        if (!File.Exists(path)) throw new UsageException("File not found.");
        if (opts.Models.Count > 1) throw new UsageException("test-extract takes a single --model.");

        var config = CliHost.BuildConfig(opts.Config, opts.Models.FirstOrDefault());
        await using var sp = CliHost.BuildServices(config);

        var mail = MailFileLoader.Load(path, sp.GetRequiredService<IPdfOcr>());
        var tz = TimeZoneInfo.FindSystemTimeZoneById(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MailReminder.Core.WorkerOptions>>().Value.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(mail.ReceivedAt, tz).DateTime);

        Console.WriteLine($"File:    {Path.GetFileName(path)}");
        Console.WriteLine($"Sender:  {Domain(mail.FromAddress)} (domain only)");
        Console.WriteLine($"Date:    {today:dd/MM/yyyy}   attachments with text: {mail.Attachments.Count}");
        if (mail.HasCalendarPart)
        {
            Console.WriteLine("Outcome: SkippedNativeInvite (calendar part found; the worker leaves these to Outlook and Gmail)");
            return 0;
        }

        if (opts.Explain) PrintExplanation(mail, sp, today);

        var host = sp.GetRequiredService<MailReminder.Core.IModelHost>();
        await host.EnsureModelInstalledAsync(ct);
        var loaded = await host.WarmAsync(ct);

        sp.GetRequiredService<EvalClock>().Now = mail.ReceivedAt;
        var result = await sp.GetRequiredService<MailReminder.Core.IExtractor>().ExtractAsync(new MailReminder.Core.ExtractionInput(mail, today), ct);

        Console.WriteLine($"Model:   {result.Model}   prompt {result.PromptVersion}   load {loaded.TotalSeconds:0.0}s   extract {result.Timing?.Elapsed.TotalSeconds:0.0}s");
        Console.WriteLine($"Items:   {result.Items.Count}");
        // Only an empty reply is shown: with items, the fields are printed below, so the raw reply adds nothing.
        if (opts.Explain && result.Items.Count == 0)
        {
            var reply = TextNormaliser.Collapse(result.RawJson);
            Console.WriteLine($"Model reply: {(reply.Length > 200 ? reply[..200] + "..." : reply)}");
        }

        var validator = sp.GetRequiredService<MailReminder.Core.IItemValidator>();
        var policy = sp.GetRequiredService<MailReminder.Core.IInvitePolicy>();
        var full = MailReminder.Core.SourceText.Full(mail);
        var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

        var n = 0;
        foreach (var item in result.Items)
        {
            Console.WriteLine($"\n[{++n}] {JsonSerializer.Serialize(item, json)}");
            var outcome = validator.Validate(item, mail);
            Console.WriteLine($"    validation: {outcome.Status}   reasons: {(outcome.Reasons.Count == 0 ? "none" : string.Join(", ", outcome.Reasons))}");
            var roles = outcome.Item is null ? [] : policy.Resolve(outcome.Item, mail).Select(a => a.Role.ToString()).ToList();
            Console.WriteLine($"    invites:    {(roles.Count == 0 ? "none" : string.Join(", ", roles))}");
            Console.WriteLine($"    source:     \"{Redaction.ExcerptAround(full, item.SourceDateText)}\"");
        }
        return 0;
    }

    /// <summary>Facts about the email that explain a result. The body is never printed; the only email-derived values are the numbers of the first date the matcher finds.</summary>
    private static void PrintExplanation(MailItem mail, IServiceProvider sp, DateOnly today)
    {
        var filters = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FiltersOptions>>().Value;
        var maxChars = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OllamaOptions>>().Value.MaxInputChars;
        var (passes, reason) = PreFilter.Explain(mail, filters);
        var cut = SourceText.Cut(mail, maxChars);
        var pdfChars = mail.Attachments.Sum(a => a.Text.Length);

        Console.WriteLine("Explain (the email body is not printed; the first date it finds is):");
        Console.WriteLine($"  subject: {mail.Subject.Length} chars   body: {mail.BodyText.Length} chars   PDF text: {pdfChars} chars   cut at {maxChars}: {(cut.Truncated ? "yes" : "no")}");
        if (mail.BodyText.Trim().Length == 0) Console.WriteLine("  WARNING: the body is empty after conversion, so the model sees nothing but the subject.");
        Console.WriteLine($"  pre-filter: {(passes ? "PASS" : "FAIL")} ({reason})");

        var parsed = DateTextMatcher.Parse(mail.Subject + "\n" + mail.BodyText);
        if (parsed is null) Console.WriteLine("  first date found: none the matcher can read in the subject or body");
        else
        {
            var resolved = DateTextMatcher.Resolve(parsed, today);
            Console.WriteLine($"  first date found (it may not be the one the model chose): day {parsed.Day}, month {parsed.Month?.ToString() ?? "(none)"}, year {parsed.Year?.ToString() ?? "(none)"}, weekday {parsed.Weekday?.ToString() ?? "(none)"}, time {parsed.Time?.ToString("HH:mm") ?? "(none)"}   -> resolves to {resolved?.ToString("dd/MM/yyyy") ?? "(cannot resolve)"} from the received date");
        }
    }

    private static string Domain(string address)
    {
        var at = address.LastIndexOf('@');
        return at >= 0 && at < address.Length - 1 ? address[(at + 1)..] : "(unknown)";
    }
}
