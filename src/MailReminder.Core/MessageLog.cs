namespace MailReminder.Core;

/// <summary>The sender's domain, the only part of the From address the message log keeps.</summary>
public static class SenderDomains
{
    /// <summary>Lower-case domain of an address, limited to letters, digits, '.' and '-'. Null when there is none.</summary>
    public static string? Of(string? address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        var at = address.LastIndexOf('@');
        if (at < 0) return null;
        var domain = new string(address[(at + 1)..].ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').ToArray());
        return domain.Length is > 0 and <= 100 ? domain : null;
    }
}

/// <summary>
/// The only free text from an email that the message log keeps: the subject and who it was from. Both are untrusted, so they are cleaned
/// before they are stored: control characters, invisible direction and formatting characters (which can make text read backwards) and
/// line breaks are removed, runs of spaces collapse to one, and the result is cut short. Always HTML-escape them when showing them.
/// </summary>
public static class MessageDetails
{
    public const int MaxSubject = 200;
    public const int MaxName = 60;
    public const int MaxAddress = 100;

    /// <summary>"Name &lt;address&gt;", or just the address when there is no name (or the name is the address). Null when there is neither.</summary>
    public static string? Sender(string? name, string? address)
    {
        var addr = Clean(address, MaxAddress);
        var who = Clean(name, MaxName);
        if (who is not null && who.Contains('@')) who = null;   // a name that is itself an address is how a sender passes for someone else
        if (who is not null && addr is not null && who.Equals(addr, StringComparison.OrdinalIgnoreCase)) who = null;
        if (addr is null) return who;
        return who is null ? addr : $"{who} <{addr}>";
    }

    public static string? Subject(string? subject) => Clean(subject, MaxSubject);

    internal static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new System.Text.StringBuilder(Math.Min(text.Length, max + 1));
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029' || (char.IsWhiteSpace(c) && !char.IsControl(c)))
            {
                pendingSpace = sb.Length > 0;   // no space at the start; one space for any run
                continue;
            }
            var category = char.GetUnicodeCategory(c);
            if (char.IsControl(c) || category is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse
                or System.Globalization.UnicodeCategory.OtherNotAssigned) continue;   // includes the direction overrides and zero-width characters
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        var s = sb.ToString();
        if (s.Length == 0) return null;
        if (s.Length <= max) return s;
        var cut = s[..max];
        if (char.IsHighSurrogate(cut[^1])) cut = cut[..^1];   // never leave half of an emoji
        return cut.TrimEnd() + "…";
    }
}

/// <summary>One item the model found in a message, trimmed to what a person needs to recognise the email. Untrusted text: always escape it.</summary>
public sealed record MessageLogItem(string Kind, string Counterparty, string? Amount, string? Date, ValidationStatus Validation, bool IsRepeat = false);   // IsRepeat: the app saw the same thing in an earlier email or already in the calendar

/// <summary>One processed message as the web page shows it. The sender and subject are there only until retention blanks them; never a body.</summary>
public sealed record MessageLogRow(
    string AccountId, string MessageId, DateTimeOffset ReceivedAt, DateTimeOffset ProcessedAt,
    MessageOutcome Outcome, int Attempts, string? SenderDomain, IReadOnlyList<MessageLogItem> Items,
    int? ItemsWaiting = null,   // items held back or rejected, recorded when the message was saved; null for rows from before v0.8.0
    string? Sender = null,      // "Name <address>", cleaned; null for rows from before v0.9.0 or after retention blanked it
    string? Subject = null);

/// <summary>
/// What to narrow the list to, on top of the date range. Every part is optional and they all have to match. The two text parts are
/// "contains" searches that ignore capitals (for ordinary letters); the reader treats them as plain text, never as a pattern.
/// </summary>
public sealed record MessageFilter(string? Account = null, StatusGroup? Status = null, string? Sender = null, string? Subject = null)
{
    public const int MaxText = 100;
    public bool IsEmpty => Account is null && Status is null && Sender is null && Subject is null;

    /// <summary>Text typed into a filter box: cleaned like stored subjects are, cut to <see cref="MaxText"/>, and null when nothing is left.</summary>
    public static string? CleanText(string? text)
    {
        var c = MessageDetails.Clean(text, MaxText + 1);   // one over, so that "cut short" can be told from "typed an ellipsis"
        if (c is null || c.Length <= MaxText) return c;
        c = c[..MaxText];
        return char.IsHighSurrogate(c[^1]) ? c[..^1] : c;
    }
}

public sealed record MessageLogQuery(DateTimeOffset From, DateTimeOffset ToExclusive, int Skip, int Take, MessageFilter? Filter = null);

/// <summary><paramref name="Accounts"/>: every account that has a row in the log (not only those matching), so the page can offer them as choices.</summary>
public sealed record MessageLogPage(IReadOnlyList<MessageLogRow> Rows, int Total, IReadOnlyList<string>? Accounts = null);

/// <summary>The message log cannot be read yet (the database is missing or not migrated). It clears once the worker has started.</summary>
public sealed class MessageLogUnavailableException(Exception inner) : Exception("The message log is not available yet.", inner);

/// <summary>Read-only view of the message log. There is deliberately no way to change anything through it.</summary>
public interface IMessageLogReader
{
    Task<MessageLogPage> ReadAsync(MessageLogQuery query, CancellationToken ct);
}

public enum StatusGroup { EventCreated, NothingToDo, NeedsYou, Failed, Shadow }

public enum ArchiveAdvice { Safe, CheckFirst, Keep }

/// <summary>What a message's outcome means for the person who owns the mailbox, and whether the app is finished with it.</summary>
public static class MessageStatus
{
    public static StatusGroup Group(MessageOutcome outcome) => outcome switch
    {
        MessageOutcome.Written => StatusGroup.EventCreated,
        MessageOutcome.Shadow => StatusGroup.Shadow,
        MessageOutcome.NoItems or MessageOutcome.SkippedFilter or MessageOutcome.SkippedNativeInvite => StatusGroup.NothingToDo,
        MessageOutcome.Review or MessageOutcome.Rejected => StatusGroup.NeedsYou,
        _ => StatusGroup.Failed,
    };

    /// <summary>Every outcome that falls in the group.</summary>
    public static IReadOnlyList<MessageOutcome> Outcomes(StatusGroup group) =>
        [.. Enum.GetValues<MessageOutcome>().Where(o => Group(o) == group)];

    public static string Label(StatusGroup group) => group switch
    {
        StatusGroup.EventCreated => "Event created",
        StatusGroup.Shadow => "Shadow mode",
        StatusGroup.NothingToDo => "Nothing found or skipped",
        StatusGroup.NeedsYou => "Needs you (review or rejected)",
        _ => "Failed",
    };

    public static string Label(MessageOutcome outcome, int attempts) => outcome switch
    {
        MessageOutcome.Written => "Event created",
        MessageOutcome.Shadow => "Shadow mode: no event written",
        MessageOutcome.NoItems => "No bill or appointment found",
        MessageOutcome.SkippedFilter => "Skipped by the filters",
        MessageOutcome.SkippedNativeInvite => "Skipped: a calendar invite",
        MessageOutcome.Review => "Held for review",
        MessageOutcome.Rejected => "Rejected: details failed the checks",
        MessageOutcome.Error when attempts >= ProcessedMessage.MaxAttempts => "Parked after repeated failures",
        _ => "Failed, will be retried",
    };

    /// <summary>
    /// What to do with the email. Safe: the app made an event from everything it found (or it was a native invite Outlook handles itself).
    /// CheckFirst: the app found nothing, or never read it, so it is only safe if you can see it is not a bill or appointment.
    /// Keep: something is waiting on you, it failed, or (shadow mode) no event exists yet.
    /// </summary>
    public static ArchiveAdvice Advice(MessageLogRow row) => Group(row.Outcome) switch
    {
        StatusGroup.EventCreated => Waiting(row) == 0 ? ArchiveAdvice.Safe : ArchiveAdvice.Keep,
        StatusGroup.NothingToDo => row.Outcome == MessageOutcome.SkippedNativeInvite ? ArchiveAdvice.Safe : ArchiveAdvice.CheckFirst,
        _ => ArchiveAdvice.Keep,
    };

    /// <summary>
    /// Items still waiting on you. The saved count is trusted; without one, the item rows are used, and a message with neither
    /// (its extraction rows were purged by retention) is unknown, which counts as waiting.
    /// </summary>
    private static int Waiting(MessageLogRow row) =>
        row.ItemsWaiting ?? (row.Items.Count > 0 ? row.Items.Count(i => i.Validation != ValidationStatus.Accepted) : 1);
}
