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

/// <summary>One item the model found in a message, trimmed to what a person needs to recognise the email. Untrusted text: always escape it.</summary>
public sealed record MessageLogItem(string Kind, string Counterparty, string? Amount, string? Date, ValidationStatus Validation);

/// <summary>One processed message as the web page shows it. Never a subject, a body or a full address.</summary>
public sealed record MessageLogRow(
    string AccountId, string MessageId, DateTimeOffset ReceivedAt, DateTimeOffset ProcessedAt,
    MessageOutcome Outcome, int Attempts, string? SenderDomain, IReadOnlyList<MessageLogItem> Items,
    int? ItemsWaiting = null);   // items held back or rejected, recorded when the message was saved; null for rows from before v0.8.0

public sealed record MessageLogQuery(DateTimeOffset From, DateTimeOffset ToExclusive, int Skip, int Take);

public sealed record MessageLogPage(IReadOnlyList<MessageLogRow> Rows, int Total);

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
