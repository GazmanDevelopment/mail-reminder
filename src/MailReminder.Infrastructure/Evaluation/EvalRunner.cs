using System.Diagnostics;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Content;

namespace MailReminder.Infrastructure.Evaluation;

/// <summary>A clock the evaluation moves to each email's received date, so date-range checks are repeatable.</summary>
public sealed class EvalClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}

public sealed record EvalSetResult(
    string SetName, SetScore Score, IReadOnlyList<TimeSpan> Latencies, IReadOnlyList<string> Warnings);

/// <summary>Runs every file in one corpus set through load, extract, validate and invite policy, then scores it.</summary>
public sealed class EvalRunner(
    IExtractor extractor, IItemValidator validator, IInvitePolicy policy, EvalClock clock, IOptions<WorkerOptions> worker)
{
    private readonly TimeZoneInfo _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);

    public static IReadOnlyList<string> FindSetDirectories(string corpusDir) =>
        Directory.EnumerateFiles(corpusDir, "expected.yaml", SearchOption.AllDirectories)
            .Select(p => Path.GetDirectoryName(p)!).Order(StringComparer.OrdinalIgnoreCase).ToList();

    public async Task<EvalSetResult> RunSetAsync(string setDir, Action<string>? progress, CancellationToken ct)
    {
        var setName = Path.GetFileName(Path.TrimEndingDirectorySeparator(setDir));
        var expected = ExpectedYamlLoader.LoadFile(Path.Combine(setDir, "expected.yaml"));

        var warnings = new List<string>();
        var onDisk = Directory.EnumerateFiles(setDir).Where(MailFileLoader.IsMailFile).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        foreach (var f in onDisk.Except(expected.Select(e => e.Name), StringComparer.OrdinalIgnoreCase).Order())
            warnings.Add($"{f}: file has no entry in expected.yaml (skipped)");
        foreach (var e in expected.Where(e => !onDisk.Contains(e.Name)))
            warnings.Add($"{e.Name}: entry has no file (skipped)");

        var runnable = expected.Where(e => onDisk.Contains(e.Name)).ToList();
        var actual = new List<ActualFile>();
        var latencies = new List<TimeSpan>();
        var i = 0;
        foreach (var e in runnable)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"[{setName}] {++i}/{runnable.Count}");
            actual.Add(await RunFileAsync(Path.Combine(setDir, e.Name), e, latencies, ct));
        }
        return new EvalSetResult(setName, EvalScorer.Score(setName, runnable, actual), latencies, warnings);
    }

    private async Task<ActualFile> RunFileAsync(string path, ExpectedFile expected, List<TimeSpan> latencies, CancellationToken ct)
    {
        var name = expected.Name;
        MailItem mail;
        try { mail = MailFileLoader.Load(path); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ActualFile(name, false, [], $"could not load file ({ex.GetType().Name})");
        }

        if (mail.HasCalendarPart) return new ActualFile(name, true, []);

        // Exported corpus files carry no sender verdict. The evaluation measures extraction and the invite rules, not sender
        // checks, so every corpus email is treated as from a verified sender. That is also the stricter way to look for false invites.
        mail = mail with { SenderAuthenticated = true };

        var local = TimeZoneInfo.ConvertTime(mail.ReceivedAt, _tz);
        var today = expected.Today ?? DateOnly.FromDateTime(local.DateTime);
        clock.Now = expected.Today is { } t
            ? new DateTimeOffset(t.ToDateTime(new TimeOnly(12, 0)), _tz.GetUtcOffset(t.ToDateTime(new TimeOnly(12, 0))))
            : mail.ReceivedAt;

        ExtractionResult result;
        var sw = Stopwatch.StartNew();
        try { result = await extractor.ExtractAsync(new ExtractionInput(mail, today), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ActualFile(name, false, [], $"extraction failed ({ex.GetType().Name}: {ex.Message})");
        }
        latencies.Add(result.Timing?.Elapsed ?? sw.Elapsed);

        var items = new List<EvaluatedItem>();
        foreach (var item in result.Items)
        {
            var outcome = validator.Validate(item, mail);
            var roles = outcome.Item is null ? [] : policy.Resolve(outcome.Item, mail).Select(a => a.Role).ToList();
            items.Add(new EvaluatedItem(item, outcome.Status, outcome.Reasons, roles));
        }
        return new ActualFile(name, false, items);
    }
}
