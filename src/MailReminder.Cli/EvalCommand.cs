using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using MailReminder.Core;
using MailReminder.Infrastructure.Evaluation;

namespace MailReminder.Cli;

public static class EvalCommand
{
    private sealed record ModelRun(string Model, TimeSpan Load, IReadOnlyList<EvalSetResult> Sets);

    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        if (opts.Positional.Count != 1) throw new UsageException("eval needs the corpus directory.");
        var corpus = opts.Positional[0];
        if (!Directory.Exists(corpus)) throw new UsageException("Corpus directory not found.");

        var sets = EvalRunner.FindSetDirectories(corpus)
            .Where(d => opts.Set is null || string.Equals(Path.GetFileName(d), opts.Set, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sets.Count == 0) throw new UsageException("No sets found: each set is a folder containing an expected.yaml.");

        List<string?> models = opts.Models.Count > 0 ? [.. opts.Models] : [null];
        var runs = new List<ModelRun>();
        foreach (var model in models)
        {
            var config = CliHost.BuildConfig(opts.Config, model);
            await using var sp = CliHost.BuildServices(config);
            var name = config["Ollama:Model"]!;

            Console.WriteLine($"=== Model {name} ===");
            var host = sp.GetRequiredService<IModelHost>();
            await host.EnsureModelInstalledAsync(ct);
            var load = await host.WarmAsync(ct);

            var results = new List<EvalSetResult>();
            foreach (var dir in sets)
                results.Add(await sp.GetRequiredService<EvalRunner>().RunSetAsync(dir, p => Console.Error.Write($"\r{p}   "), ct));
            Console.Error.Write("\r" + new string(' ', 40) + "\r");

            foreach (var r in results) PrintSet(r);
            runs.Add(new ModelRun(name, load, results));
        }

        PrintComparison(runs, opts.ReportTiming);
        return runs.Any(r => r.Sets.Any(s => s.Score.Errors > 0)) ? 1 : 0;
    }

    private static void PrintSet(EvalSetResult r)
    {
        var s = r.Score;
        Console.WriteLine($"\n-- Set '{r.SetName}': {s.Files} files, {s.ExpectedItems} expected items --");
        foreach (var w in r.Warnings) Console.WriteLine($"  warning: {w}");
        Console.WriteLine($"  Precision (accepted):    {Pct(s.Precision)}  ({s.CorrectAccepted}/{s.Accepted})");
        Console.WriteLine($"  Recall:                  {Pct(s.Recall)}  ({s.Recalled}/{s.ExpectedItems})");
        Console.WriteLine($"  Date exact-match:        {Pct(s.DateExactMatch)}  ({s.PairedExactDate}/{s.Paired})");
        Console.WriteLine($"  Spouse false positives:  {s.SpouseFalsePositives}    spouse misses: {s.SpouseMisses}");
        Console.WriteLine($"  Outcome mismatches:      {s.OutcomeMismatches}    errors: {s.Errors}    rejected by validator: {s.Rejected}");
        foreach (var d in s.Diffs)
        {
            Console.WriteLine($"  {d.Name}");
            foreach (var l in d.Lines) Console.WriteLine($"      {l}");
        }
    }

    private static void PrintComparison(List<ModelRun> runs, bool timing)
    {
        Console.WriteLine("\n=== Summary ===");
        var cols = new List<string> { "Model", "Set", "Precision", "Recall", "DateMatch", "SpouseFP", "Errors" };
        if (timing) cols.AddRange(["Load(s)", "Mean(s)", "P95(s)", "Max(s)"]);
        var rows = new List<string[]> { cols.ToArray() };
        foreach (var run in runs)
            foreach (var set in run.Sets)
            {
                var s = set.Score;
                var row = new List<string> { run.Model, set.SetName, Pct(s.Precision), Pct(s.Recall), Pct(s.DateExactMatch), s.SpouseFalsePositives.ToString(), s.Errors.ToString() };
                if (timing)
                {
                    var l = set.Latencies.Select(t => t.TotalSeconds).Order().ToList();
                    row.AddRange([run.Load.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture),
                        l.Count == 0 ? "-" : l.Average().ToString("0.0", CultureInfo.InvariantCulture),
                        l.Count == 0 ? "-" : l[Math.Min(l.Count - 1, (int)Math.Ceiling(l.Count * 0.95) - 1)].ToString("0.0", CultureInfo.InvariantCulture),
                        l.Count == 0 ? "-" : l[^1].ToString("0.0", CultureInfo.InvariantCulture)]);
                }
                rows.Add(row.ToArray());
            }

        var widths = Enumerable.Range(0, cols.Count).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var (row, idx) in rows.Select((r, i) => (r, i)))
        {
            Console.WriteLine(string.Join("  ", row.Select((cell, c) => cell.PadRight(widths[c]))));
            if (idx == 0) Console.WriteLine(string.Join("  ", widths.Select(w => new string('-', w))));
        }

        Console.WriteLine("\nGate (real set): precision >= 95%, date exact-match 100%, spouse false positives 0.");
    }

    private static string Pct(double? v) => v is null ? "n/a" : (v.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
}
