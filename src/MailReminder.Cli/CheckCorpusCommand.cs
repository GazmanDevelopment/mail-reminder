using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Evaluation;

namespace MailReminder.Cli;

/// <summary>Loads every corpus file and checks every expected.yaml. No model call, and no email text is printed.</summary>
public static class CheckCorpusCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        if (opts.Positional.Count != 1) throw new UsageException("check-corpus needs the corpus directory.");
        var corpus = opts.Positional[0];
        if (!Directory.Exists(corpus)) throw new UsageException("Corpus directory not found.");

        var sets = EvalRunner.FindSetDirectories(corpus);
        if (sets.Count == 0) throw new UsageException("No sets found: each set is a folder containing an expected.yaml.");

        var problems = 0;
        foreach (var dir in sets)
        {
            var name = Path.GetFileName(dir);
            Console.WriteLine($"-- Set '{name}' --");
            IReadOnlyList<MailReminder.Core.ExpectedFile> expected;
            try { expected = ExpectedYamlLoader.LoadFile(Path.Combine(dir, "expected.yaml")); }
            catch (ExpectedFormatException ex)
            {
                Console.WriteLine("  expected.yaml: INVALID\n" + string.Join("\n", ex.Problems.Select(p => "    - " + p)));
                problems += ex.Problems.Count;
                continue;
            }

            var files = Directory.EnumerateFiles(dir).Where(MailFileLoader.IsMailFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            var names = expected.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int ok = 0, empty = 0, calendar = 0, withAttachments = 0;
            foreach (var f in files)
            {
                var fileName = Path.GetFileName(f);
                try
                {
                    var mail = MailFileLoader.Load(f);
                    ok++;
                    if (mail.BodyText.Trim().Length == 0 && mail.Attachments.Count == 0) { empty++; Console.WriteLine($"  {fileName}: loaded but has no text"); }
                    if (mail.HasCalendarPart) calendar++;
                    if (mail.Attachments.Count > 0) withAttachments++;
                    if (!names.Contains(fileName)) { problems++; Console.WriteLine($"  {fileName}: no entry in expected.yaml"); }
                    if (expected.FirstOrDefault(e => e.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase)) is { Outcome: MailReminder.Core.ExpectedOutcome.SkippedNativeInvite } && !mail.HasCalendarPart)
                    { problems++; Console.WriteLine($"  {fileName}: expected a native invite but no calendar part was found"); }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    problems++;
                    Console.WriteLine($"  {fileName}: COULD NOT LOAD ({Describe(ex)})");
                }
            }
            foreach (var e in expected.Where(e => !files.Any(f => Path.GetFileName(f).Equals(e.Name, StringComparison.OrdinalIgnoreCase))))
            { problems++; Console.WriteLine($"  {e.Name}: entry has no file"); }

            Console.WriteLine($"  files: {files.Count}, loaded: {ok}, no text: {empty}, calendar parts: {calendar}, with PDF text: {withAttachments}");
            Console.WriteLine($"  expected entries: {expected.Count}, expected items: {expected.Sum(e => e.Items.Count)}");
        }

        Console.WriteLine(problems == 0 ? "\nOK" : $"\n{problems} problem(s)");
        return Task.FromResult(problems == 0 ? 0 : 1);
    }

    /// <summary>Exception types and messages only. Library error messages don't contain email text.</summary>
    private static string Describe(Exception ex)
    {
        var inner = ex.InnerException is null ? "" : $" <- {ex.InnerException.GetType().Name}: {Trim(ex.InnerException.Message)}";
        return $"{ex.GetType().Name}: {Trim(ex.Message)}{inner}";
    }

    private static string Trim(string s) => s.Length > 160 ? s[..160] + "..." : s;
}
