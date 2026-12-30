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
public sealed record MessageLogItem(string Kind, string Counterparty, string? Amount, string? Date, ValidationStatus Validation, bool IsRepeat = false,
    ItemInvites? Invites = null);   // IsRepeat: the app saw the same thing in an earlier email or already in the calendar. Invites: null when this item has no reminder of its own (nothing found, held for review, or a repeat)

/// <summary>
/// What the reminder made from one item says about who is invited. <see cref="Resolved"/> is who the invite policy chose (recorded in shadow
/// mode too); <see cref="Invited"/> is who a real event was created with, or null when that was not recorded (the event already existed,
/// or the row is from before it was recorded). Never an address: roles only.
/// </summary>
public sealed record ItemInvites(IReadOnlyList<InviteRole> Resolved, IReadOnlyList<InviteRole>? Invited, ReminderStatus Status,
    SuggestReason SuggestWhy = SuggestReason.None);   // SuggestWhy: the model asked for the spouse but the app only added a "Suggested: invite ..." note

/// <summary>Whether one role (work or spouse) is invited. Listed from the weakest to the strongest, which is also the order they win in.</summary>
public enum InviteState
{
    None,         // no event or reminder to speak of (nothing found, held for review, a repeat)
    NotInvited,   // the policy did not choose this person
    Unknown,      // an event exists but who was invited was not recorded
    Suggested,    // the spouse only: the model asked for her, but the sender was not trusted or not verified, so the event just carries a "Suggested" note
    SwitchedOff,  // the policy chose this person, but the option is off in the settings, so the real event has no invite for them
    WouldInvite,  // shadow mode: this person would be invited once the app writes events
    Invited,      // the real event was created with this person on it
}

/// <summary>
/// Which invitees are switched on in the settings (<c>Invitees.Work.Enabled</c> and <c>Invitees.Spouse.Enabled</c>). In shadow mode the app
/// records everyone the policy chose, switched on or not, so "would invite" has to ask the settings what going live would really do.
/// </summary>
public sealed record InviteSwitches(bool Work, bool Spouse)
{
    public static readonly InviteSwitches AllOn = new(true, true);
    public bool IsOn(InviteRole role) => role == InviteRole.Work ? Work : Spouse;
}

public static class MessageInvites
{
    public static InviteState For(MessageLogItem item, InviteRole role, InviteSwitches? switches = null)
    {
        if (item.Invites is not { } i || i.Status is ReminderStatus.Review or ReminderStatus.Failed) return InviteState.None;
        if (i.Invited?.Contains(role) == true) return InviteState.Invited;
        var resolved = i.Resolved.Contains(role);
        if (i.Status == ReminderStatus.Shadow && resolved)
            return (switches ?? InviteSwitches.AllOn).IsOn(role) ? InviteState.WouldInvite : InviteState.SwitchedOff;
        if (role == InviteRole.Spouse && !resolved && i.SuggestWhy != SuggestReason.None) return InviteState.Suggested;
        if (i.Status == ReminderStatus.Shadow) return InviteState.NotInvited;
        if (i.Invited is null) return InviteState.Unknown;   // a real event, with no record of who was put on it
        return resolved ? InviteState.SwitchedOff : InviteState.NotInvited;
    }

    /// <summary>The strongest answer across a message's items, so an email with a bill and an appointment shows "Invited" if either invited.</summary>
    public static InviteState For(MessageLogRow row, InviteRole role, InviteSwitches? switches = null) => Detail(row, role, switches).State;

    /// <summary>The state, and for "Suggested" the reason, taken from the item that gave the strongest answer.</summary>
    public static (InviteState State, SuggestReason Why) Detail(MessageLogRow row, InviteRole role, InviteSwitches? switches = null)
    {
        var best = (State: InviteState.None, Why: SuggestReason.None);
        foreach (var item in row.Items)
        {
            var state = For(item, role, switches);
            if (state > best.State) best = (state, state == InviteState.Suggested ? item.Invites!.SuggestWhy : SuggestReason.None);
        }
        return best;
    }

    /// <summary>The words in a table cell: "Suggested: sender not verified" and so on.</summary>
    public static string Label(InviteState state, SuggestReason why) =>
        state == InviteState.Suggested && SuggestReasons.Text(why) is { Length: > 0 } text ? $"Suggested: {text}" : Label(state);

    public static string Label(InviteState state) => state switch
    {
        InviteState.Invited => "Invited",
        InviteState.WouldInvite => "Would invite",
        InviteState.SwitchedOff => "Switched off",
        InviteState.Unknown => "Not recorded",
        InviteState.Suggested => "Suggested",
        InviteState.NotInvited => "No",
        _ => "-",
    };
}   // IsRepeat: the app saw the same thing in an earlier email or already in the calendar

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
public sealed record MessageFilter(string? Account = null, StatusGroup? Status = null, string? Sender = null, string? Subject = null, InviteFilter? Invite = null)
{
    public const int MaxText = 100;
    public bool IsEmpty => Account is null && Status is null && Sender is null && Subject is null && Invite is null;

    /// <summary>Text typed into a filter box: cleaned like stored subjects are, cut to <see cref="MaxText"/>, and null when nothing is left.</summary>
    public static string? CleanText(string? text)
    {
        var c = MessageDetails.Clean(text, MaxText + 1);   // one over, so that "cut short" can be told from "typed an ellipsis"
        if (c is null || c.Length <= MaxText) return c;
        c = c[..MaxText];
        return char.IsHighSurrogate(c[^1]) ? c[..^1] : c;
    }
}

/// <summary>Emails where someone is invited, or would be in shadow mode: anyone, or just the work or spouse invitee.</summary>
public enum InviteFilter { Anyone, Work, Spouse }

/// <param name="Switches">Which invitees are on in the settings, for the invite filter (null: all on).</param>
public sealed record MessageLogQuery(DateTimeOffset From, DateTimeOffset ToExclusive, int Skip, int Take, MessageFilter? Filter = null, InviteSwitches? Switches = null);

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
