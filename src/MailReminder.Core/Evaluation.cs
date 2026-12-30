using System.Globalization;

namespace MailReminder.Core;

public enum ExpectedOutcome { Items, SkippedNativeInvite }

public sealed record ExpectedItem(
    ItemKind Kind, string? DueDate, string? Start, string? End,
    decimal? Amount, string? Reference, string? LocationContains,
    bool InviteSpouse, ValidationStatus? Validation, string? Counterparty)
{
    /// <summary>The date (bills) or start (appointments) that must match exactly.</summary>
    public string? Key => Kind == ItemKind.Bill ? DueDate : Start;
}

public sealed record ExpectedFile(
    string Name, ExpectedOutcome Outcome, DateOnly? Today, string? Note, IReadOnlyList<ExpectedItem> Items);

public sealed record EvaluatedItem(
    ExtractedItem Item, ValidationStatus Status, IReadOnlyList<string> Reasons, IReadOnlyList<InviteRole> Roles);

/// <summary>What the pipeline did with one corpus file. <see cref="Error"/> is set when loading or extraction failed.</summary>
public sealed record ActualFile(
    string Name, bool SkippedNativeInvite, IReadOnlyList<EvaluatedItem> Items, string? Error = null);

public sealed record FileDiff(string Name, IReadOnlyList<string> Lines);

public sealed record SetScore(
    string SetName,
    int Files,
    int ExpectedItems,
    int Accepted,
    int CorrectAccepted,
    int Paired,
    int PairedExactDate,
    int Recalled,
    int Rejected,
    int Errors,
    int SpouseFalsePositives,
    int SpouseMisses,
    int OutcomeMismatches,
    IReadOnlyList<FileDiff> Diffs)
{
    public double? Precision => Accepted == 0 ? null : (double)CorrectAccepted / Accepted;
    public double? Recall => ExpectedItems == 0 ? null : (double)Recalled / ExpectedItems;
    public double? DateExactMatch => Paired == 0 ? null : (double)PairedExactDate / Paired;
}

/// <summary>Scores extraction results against expected answers. See docs/corpus.md for the definitions.</summary>
public static class EvalScorer
{
    public static SetScore Score(string setName, IReadOnlyList<ExpectedFile> expected, IReadOnlyList<ActualFile> actual)
    {
        var byName = actual.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        int expectedItems = 0, accepted = 0, correctAccepted = 0, paired = 0, exact = 0, recalled = 0,
            rejected = 0, errors = 0, spouseFp = 0, spouseMiss = 0, outcomeMismatches = 0, files = 0;
        var diffs = new List<FileDiff>();

        foreach (var e in expected)
        {
            files++;
            expectedItems += e.Items.Count;
            var lines = new List<string>();

            if (!byName.TryGetValue(e.Name, out var a))
            {
                lines.Add("NOT RUN: no result for this file");
                diffs.Add(new FileDiff(e.Name, lines));
                continue;
            }

            if (a.Error is not null)
            {
                errors++;
                lines.Add($"ERROR: {a.Error}");
                foreach (var m in e.Items) lines.Add($"MISSED {Describe(m)}");
                diffs.Add(new FileDiff(e.Name, lines));
                continue;
            }

            var wantsSkip = e.Outcome == ExpectedOutcome.SkippedNativeInvite;
            if (wantsSkip != a.SkippedNativeInvite)
            {
                outcomeMismatches++;
                lines.Add(wantsSkip ? "OUTCOME: expected skipped_native_invite, but it was processed"
                                    : "OUTCOME: skipped as a native invite, but items were expected");
            }

            var live = a.Items.Where(i => i.Status != ValidationStatus.Rejected).ToList();
            rejected += a.Items.Count - live.Count;
            foreach (var r in a.Items.Where(i => i.Status == ValidationStatus.Rejected))
                lines.Add($"REJECTED {DescribeActual(r.Item)} [{string.Join(", ", r.Reasons)}]");

            var pairs = Pair(e.Items, live);
            var pairedExpected = new HashSet<int>();
            var pairedActual = new HashSet<int>();

            foreach (var (ei, ai) in pairs)
            {
                pairedExpected.Add(ei); pairedActual.Add(ai);
                var exp = e.Items[ei]; var act = live[ai];
                paired++;
                recalled++;
                var keyMatches = string.Equals(exp.Key, ActualKey(act.Item), StringComparison.Ordinal);
                if (keyMatches) exact++;
                var problems = Compare(exp, act, keyMatches);
                if (problems.Count > 0) lines.Add($"MISMATCH {Describe(exp)}: {string.Join("; ", problems)}");
                if (act.Status == ValidationStatus.Accepted)
                {
                    accepted++;
                    if (problems.Count == 0) correctAccepted++;
                }
                if (exp.InviteSpouse && !(act.Item.InviteSpouse || act.Roles.Contains(InviteRole.Spouse)))
                {
                    spouseMiss++;
                    lines.Add($"SPOUSE MISS {Describe(exp)}: partner should be invited but was not flagged");
                }
            }

            for (var i = 0; i < e.Items.Count; i++)
                if (!pairedExpected.Contains(i)) lines.Add($"MISSED {Describe(e.Items[i])}");

            for (var i = 0; i < live.Count; i++)
            {
                var act = live[i];
                if (!pairedActual.Contains(i))
                {
                    if (act.Status == ValidationStatus.Accepted) accepted++;
                    lines.Add($"UNEXPECTED {act.Status.ToString().ToLowerInvariant()} {DescribeActual(act.Item)}");
                }
                var flagged = act.Item.InviteSpouse || act.Roles.Contains(InviteRole.Spouse);
                var wanted = pairs.Any(p => p.Actual == i && e.Items[p.Expected].InviteSpouse);
                if (flagged && !wanted)
                {
                    spouseFp++;
                    lines.Add($"SPOUSE FALSE POSITIVE {DescribeActual(act.Item)}");
                }
            }

            if (lines.Count > 0) diffs.Add(new FileDiff(e.Name, lines));
        }

        return new SetScore(setName, files, expectedItems, accepted, correctAccepted, paired, exact, recalled,
            rejected, errors, spouseFp, spouseMiss, outcomeMismatches, diffs);
    }

    /// <summary>Greedy pairing: same kind, smallest date distance first, each item used once.</summary>
    private static List<(int Expected, int Actual)> Pair(IReadOnlyList<ExpectedItem> expected, IReadOnlyList<EvaluatedItem> actual)
    {
        var candidates = new List<(int E, int A, TimeSpan Dist)>();
        for (var e = 0; e < expected.Count; e++)
            for (var a = 0; a < actual.Count; a++)
                if (expected[e].Kind == actual[a].Item.Kind)
                    candidates.Add((e, a, Distance(expected[e].Key, ActualKey(actual[a].Item))));

        var usedE = new HashSet<int>(); var usedA = new HashSet<int>();
        var result = new List<(int, int)>();
        foreach (var c in candidates.OrderBy(c => c.Dist).ThenBy(c => c.E).ThenBy(c => c.A))
        {
            if (usedE.Contains(c.E) || usedA.Contains(c.A)) continue;
            usedE.Add(c.E); usedA.Add(c.A);
            result.Add((c.E, c.A));
        }
        return result;
    }

    private static string? ActualKey(ExtractedItem i) => i.Kind == ItemKind.Bill ? i.DueDate : i.Start;

    private static TimeSpan Distance(string? a, string? b)
    {
        var da = ParseKey(a); var db = ParseKey(b);
        return da is null || db is null ? TimeSpan.MaxValue : (da.Value - db.Value).Duration();
    }

    private static DateTime? ParseKey(string? s)
    {
        if (s is null) return null;
        if (DateTime.TryParseExact(s, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return dt;
        if (DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)) return dt;
        return null;
    }

    private static List<string> Compare(ExpectedItem e, EvaluatedItem a, bool keyMatches)
    {
        var x = a.Item;
        var p = new List<string>();
        if (!keyMatches) p.Add($"{(e.Kind == ItemKind.Bill ? "due_date" : "start")} expected {e.Key} got {ActualKey(x) ?? "null"}");
        if (e.End is not null && e.End != x.End) p.Add($"end expected {e.End} got {x.End ?? "null"}");
        if (e.Amount is { } amount && x.Amount != amount) p.Add($"amount expected {amount} got {x.Amount?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
        if (e.Reference is not null && NormaliseRef(e.Reference) != NormaliseRef(x.Reference)) p.Add($"reference expected {e.Reference} got {x.Reference ?? "null"}");
        if (e.LocationContains is not null && x.Location?.Contains(e.LocationContains, StringComparison.OrdinalIgnoreCase) != true)
            p.Add($"location should contain '{e.LocationContains}', got {x.Location ?? "null"}");
        if (e.Validation is { } v && v != a.Status) p.Add($"validation expected {v.ToString().ToLowerInvariant()} got {a.Status.ToString().ToLowerInvariant()} ({string.Join(",", a.Reasons)})");
        return p;
    }

    private static string NormaliseRef(string? s) =>
        new((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string Describe(ExpectedItem i) =>
        $"{i.Kind.ToString().ToLowerInvariant()} {i.Key}";

    private static string DescribeActual(ExtractedItem i) =>
        $"{i.Kind.ToString().ToLowerInvariant()} {ActualKey(i) ?? "(no date)"}";
}
