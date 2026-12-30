using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace MailReminder.Infrastructure.Evaluation;

public sealed class ExpectedFormatException(IReadOnlyList<string> problems)
    : Exception("expected.yaml has problems:\n  - " + string.Join("\n  - ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>Reads and checks an expected.yaml (format: docs/corpus.md).</summary>
public static partial class ExpectedYamlLoader
{
    private sealed class RawEntry
    {
        public string? Note { get; set; }
        public string? Outcome { get; set; }
        public string? Today { get; set; }
        public List<RawItem>? Items { get; set; }
    }

    private sealed class RawItem
    {
        public string? Kind { get; set; }
        public string? DueDate { get; set; }
        public string? Start { get; set; }
        public string? End { get; set; }
        public decimal? Amount { get; set; }
        public string? Reference { get; set; }
        public string? LocationContains { get; set; }
        public bool? InviteSpouse { get; set; }
        public string? Validation { get; set; }
        public string? Counterparty { get; set; }
    }

    public static IReadOnlyList<ExpectedFile> LoadFile(string path) => Parse(File.ReadAllText(path));

    public static IReadOnlyList<ExpectedFile> Parse(string yaml)
    {
        Dictionary<string, RawEntry>? raw;
        try
        {
            raw = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build()
                .Deserialize<Dictionary<string, RawEntry>>(yaml);
        }
        catch (YamlException ex)
        {
            throw new ExpectedFormatException([$"line {ex.Start.Line}: {ex.InnerException?.Message ?? ex.Message}"]);
        }

        var problems = new List<string>();
        var result = new List<ExpectedFile>();
        foreach (var (name, entry) in (raw ?? []).OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (entry is null) { problems.Add($"{name}: entry is empty"); continue; }
            result.Add(Convert(name, entry, problems));
        }
        if (problems.Count > 0) throw new ExpectedFormatException(problems);
        return result;
    }

    private static ExpectedFile Convert(string name, RawEntry e, List<string> problems)
    {
        var outcome = ExpectedOutcome.Items;
        switch (e.Outcome?.ToLowerInvariant())
        {
            case null: case "items": break;
            case "skipped_native_invite": outcome = ExpectedOutcome.SkippedNativeInvite; break;
            default: problems.Add($"{name}: outcome must be items or skipped_native_invite"); break;
        }

        DateOnly? today = null;
        if (e.Today is not null)
        {
            if (DateOnly.TryParseExact(e.Today, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) today = t;
            else problems.Add($"{name}: today must be YYYY-MM-DD");
        }

        if (e.Items is null) problems.Add($"{name}: 'items' is required (use items: [] for none)");
        var items = new List<ExpectedItem>();
        var n = 0;
        foreach (var it in e.Items ?? [])
        {
            n++;
            var where = $"{name} item {n}";
            if (it is null) { problems.Add($"{where}: item is empty"); continue; }
            var item = ConvertItem(where, it, problems);
            if (item is not null) items.Add(item);
        }
        if (outcome == ExpectedOutcome.SkippedNativeInvite && items.Count > 0)
            problems.Add($"{name}: a skipped_native_invite file should have items: []");
        return new ExpectedFile(name, outcome, today, e.Note, items);
    }

    private static ExpectedItem? ConvertItem(string where, RawItem it, List<string> problems)
    {
        var before = problems.Count;
        ItemKind kind = default;
        switch (it.Kind?.ToLowerInvariant())
        {
            case "bill": kind = ItemKind.Bill; break;
            case "appointment": kind = ItemKind.Appointment; break;
            default: problems.Add($"{where}: kind must be bill or appointment"); return null;
        }

        if (kind == ItemKind.Bill)
        {
            if (it.DueDate is null) problems.Add($"{where}: a bill needs due_date");
            else if (!DateOnly.TryParseExact(it.DueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) problems.Add($"{where}: due_date must be a real YYYY-MM-DD date");
            if (it.Start is not null || it.End is not null) problems.Add($"{where}: a bill must not have start or end");
        }
        else
        {
            if (it.Start is null) problems.Add($"{where}: an appointment needs start");
            if (it.DueDate is not null) problems.Add($"{where}: an appointment must not have due_date");
            var start = ParseDateTime(where, "start", it.Start, problems);
            var end = ParseDateTime(where, "end", it.End, problems);
            if (start is { } s && end is { } en && en <= s) problems.Add($"{where}: end must be after start");
            if (it.Amount is not null) problems.Add($"{where}: amount only applies to bills");
        }

        if (it.Amount is <= 0) problems.Add($"{where}: amount must be positive");
        if (it.Reference is not null && string.IsNullOrWhiteSpace(it.Reference)) problems.Add($"{where}: reference must not be blank");

        ValidationStatus? validation = null;
        switch (it.Validation?.ToLowerInvariant())
        {
            case null: break;
            case "accepted": validation = ValidationStatus.Accepted; break;
            case "review": validation = ValidationStatus.Review; break;
            default: problems.Add($"{where}: validation must be accepted or review"); break;
        }

        return problems.Count > before
            ? null
            : new ExpectedItem(kind, it.DueDate, it.Start, it.End, it.Amount, it.Reference, it.LocationContains,
                it.InviteSpouse ?? false, validation, it.Counterparty);
    }

    private static DateTime? ParseDateTime(string where, string field, string? value, List<string> problems)
    {
        if (value is null) return null;
        if (!DateTimePattern().IsMatch(value) ||
            !DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            problems.Add($"{where}: {field} must be a real local time as YYYY-MM-DDTHH:mm");
            return null;
        }
        return dt;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$")]
    private static partial Regex DateTimePattern();
}
