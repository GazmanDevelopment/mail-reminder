using System.Globalization;

namespace MailReminder.Core;

/// <summary>
/// What is compared when deciding that two items describe the same thing: the kind, a cleaned-up name, when (an appointment's start
/// to the minute as <c>yyyy-MM-ddTHH:mm</c>, a bill's due date as <c>yyyy-MM-dd</c>) and, for bills, the amount and reference.
/// Saved with each reminder so later emails can be compared with it. Nothing here is an email address or any email text.
/// </summary>
public sealed record ItemMatch(ItemKind Kind, string Party, string At, string? Amount = null, string? Reference = null);

/// <summary>A reminder saved earlier, as seen by the duplicate check.</summary>
public sealed record ReminderMatchRecord(string DedupeKey, ReminderStatus Status, string? GraphEventId, ItemMatch Match)
{
    public bool IsWritten => GraphEventId is not null;
}

/// <summary>An event already in the owner's calendar (read-only: id and subject, nothing else).</summary>
public sealed record ExistingEvent(string Id, string Subject, string? Key = null);   // Key: the dedupe key this app put on the event, if it made it

/// <summary>
/// Decides whether a new item is "probably the same" as an earlier one: a confirmation that follows a booking, the same bill worded
/// a little differently. It can only ever <em>suppress</em> a second calendar event. It never changes who is invited. The rules are
/// deliberately conservative: two real visits to the same provider on one day (a morning and an afternoon) must stay separate, so
/// the start times have to be close, not just the day.
/// </summary>
public static class DuplicateMatcher
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal) { "the", "and", "of", "pty", "ltd", "limited", "inc", "llc" };
    private const int MinSharedLength = 4;

    public static ItemMatch For(ValidatedItem item) => item.Kind == ItemKind.Appointment
        ? new(item.Kind, NormaliseParty(item.Counterparty), item.Start!.Value.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture))
        : new(item.Kind, NormaliseParty(item.Counterparty), item.DueDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
              item.Amount?.ToString("0.00", CultureInfo.InvariantCulture), NormaliseReference(item.Reference));

    /// <summary>Lower case, apostrophes dropped, everything else that is not a letter or digit becomes a space, and filler words ("the", "pty", "ltd") are removed.</summary>
    public static string NormaliseParty(string? name) => string.Join(' ', Tokens(name));

    private static List<string> Tokens(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return [];
        var cleaned = new string(name.ToLowerInvariant()
            .Where(c => c is not ('\'' or '\u2019' or '`'))
            .Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        return [.. cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !StopWords.Contains(t))];
    }

    private static string? NormaliseReference(string? reference)
    {
        var r = new string((reference ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        return r.Length == 0 ? null : r;
    }

    /// <summary>
    /// The same name, or one that is the other plus more words ("TGI Fridays" and "TGI Fridays Gosford"). The shorter name must be at
    /// least four characters, so a bare "Dr" or "Mr" never matches everything.
    /// </summary>
    public static bool SameParty(string a, string b)
    {
        var ta = Tokens(a); var tb = Tokens(b);
        if (ta.Count == 0 || tb.Count == 0) return false;
        var (small, large) = ta.Count <= tb.Count ? (ta, tb) : (tb, ta);
        if (!small.All(large.Contains)) return false;
        return small.Sum(t => t.Length) >= MinSharedLength;
    }

    /// <summary>
    /// Appointments: a matching name and a start within <paramref name="windowMinutes"/> minutes. Bills: a matching name, the same due date,
    /// and either the same amount or the same reference, with nothing that both emails give disagreeing. A bill where one email gives
    /// neither is <em>not</em> matched: an extra event is better than a bill that never gets one.
    /// </summary>
    public static bool Similar(ItemMatch a, ItemMatch b, int windowMinutes)
    {
        if (a.Kind != b.Kind || !SameParty(a.Party, b.Party)) return false;
        if (a.Kind == ItemKind.Appointment)
        {
            if (!TryTime(a.At, out var ta) || !TryTime(b.At, out var tb)) return false;
            return Math.Abs((ta - tb).TotalMinutes) <= windowMinutes;
        }
        if (a.At != b.At) return false;
        var amountSame = a.Amount is not null && a.Amount == b.Amount;
        var referenceSame = a.Reference is not null && a.Reference == b.Reference;
        var amountDiffers = a.Amount is not null && b.Amount is not null && a.Amount != b.Amount;
        var referenceDiffers = a.Reference is not null && b.Reference is not null && a.Reference != b.Reference;
        return (amountSame || referenceSame) && !amountDiffers && !referenceDiffers;
    }

    /// <summary>The range of <c>At</c> values worth loading from the store for <paramref name="m"/>. Text order is time order for both formats.</summary>
    public static (string From, string To) AtRange(ItemMatch m, int windowMinutes)
    {
        if (m.Kind != ItemKind.Appointment || !TryTime(m.At, out var t)) return (m.At, m.At);
        const string f = "yyyy-MM-dd'T'HH:mm";
        return (t.AddMinutes(-windowMinutes).ToString(f, CultureInfo.InvariantCulture), t.AddMinutes(windowMinutes).ToString(f, CultureInfo.InvariantCulture));
    }

    /// <summary>Does a calendar event's subject mention the item's name? ("TGI Fridays dinner" mentions "TGI Fridays".)</summary>
    public static bool SubjectMentions(string? subject, string party)
    {
        var s = Tokens(subject); var p = Tokens(party);
        return p.Count > 0 && p.Sum(t => t.Length) >= MinSharedLength && p.All(s.Contains);
    }

    private static bool TryTime(string at, out DateTime t) =>
        DateTime.TryParseExact(at, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
}
