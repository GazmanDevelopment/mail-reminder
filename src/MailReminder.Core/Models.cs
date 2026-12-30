namespace MailReminder.Core;

public enum ItemKind { Bill, Appointment }

public enum ValidationStatus { Accepted, Review, Rejected }

public enum InviteRole { Spouse, Work }

public enum EventShowAs { Free, Busy }

public enum CalendarWriteStatus { Created, AlreadyExists, Shadow }

/// <summary>Final per-message outcome stored in processed_messages.</summary>
public enum MessageOutcome
{
    SkippedNativeInvite, SkippedFilter, NoItems, Rejected, Review, Written, Shadow, Error
}

public sealed record AttachmentText(string Name, string Text);

public sealed record MailItem(
    string AccountId, string SourceKind, string MessageId,
    DateTimeOffset ReceivedAt, string FromAddress, string? FromName,
    string Subject, string BodyText,
    IReadOnlyList<AttachmentText> Attachments, bool HasCalendarPart,
    bool? SenderAuthenticated = null);   // SPF/DKIM/DMARC result: true = passed, false = failed, null = unknown (not checked yet)

/// <summary>One item as returned by the model. Untrusted: dates are still strings.</summary>
public sealed record ExtractedItem(
    ItemKind Kind, string Title, string Counterparty,
    string? DueDate, string? Start, string? End, bool AllDay,
    string? Location, decimal? Amount, string? Reference,
    string SourceDateText, bool InviteSpouse, string? InviteEvidence, double Confidence);

public sealed record ExtractionInput(MailItem Mail, DateOnly Today);

/// <summary>Wall-clock time for one extraction, and the model load time Ollama reported (if any).</summary>
public sealed record ExtractionTiming(TimeSpan Elapsed, TimeSpan? ModelLoad);

public sealed record ExtractionResult(
    IReadOnlyList<ExtractedItem> Items, string Model, string PromptVersion, string RawJson,
    ExtractionTiming? Timing = null);

/// <summary>An item that passed shape checks, with parsed dates and sanitised text.</summary>
public sealed record ValidatedItem(
    ItemKind Kind, string Title, string Counterparty,
    DateOnly? DueDate, DateTime? Start, DateTime? End, bool AllDay,
    string? Location, decimal? Amount, string? Reference,
    bool InviteSpouse, string? InviteEvidence,
    ValidationStatus Status, IReadOnlyList<string> Reasons)
{
    /// <summary>Local calendar date the item falls on.</summary>
    public DateOnly LocalDate => DueDate ?? DateOnly.FromDateTime(Start!.Value);
}

public sealed record ValidationOutcome(
    ValidationStatus Status, IReadOnlyList<string> Reasons, ValidatedItem? Item);

public sealed record Attendee(InviteRole Role);

/// <summary>Why the spouse was only suggested (a "Suggested: invite ..." note) and not invited. Saved with the reminder so the web page can say.</summary>
[Flags]
public enum SuggestReason { None = 0, SenderNotTrusted = 1, SenderNotVerified = 2 }

public static class SuggestReasons
{
    /// <summary>Plain words for the page and the CLI, such as "sender not verified".</summary>
    public static string Text(SuggestReason why) => why switch
    {
        SuggestReason.SenderNotTrusted => "sender not trusted",
        SuggestReason.SenderNotVerified => "sender not verified",
        _ when why.HasFlag(SuggestReason.SenderNotTrusted) && why.HasFlag(SuggestReason.SenderNotVerified) => "sender not trusted or verified",
        _ => "",
    };

    /// <summary>The value saved in the database. Only the known flags survive, so a bad stored number can never mean anything else.</summary>
    public static SuggestReason FromStored(long? value) =>
        value is null ? SuggestReason.None : (SuggestReason)(value.Value & (long)(SuggestReason.SenderNotTrusted | SuggestReason.SenderNotVerified));
}

/// <param name="SuggestWhy">Set when <paramref name="SuggestSpouse"/> is true because the sender was not trusted or not verified.</param>
/// <param name="WhyNot">Plain-language reasons each person was NOT invited, for the CLI. Fixed wording and configuration facts only: never anything from the email.</param>
/// <param name="UsedAuthExemption">True when someone was invited only because the sender is on AuthExemptSenders and the result was unknown. The pipeline logs it.</param>
public sealed record InviteDecision(IReadOnlyList<Attendee> Attendees, bool SuggestSpouse, SuggestReason SuggestWhy = SuggestReason.None,
    IReadOnlyList<string>? WhyNot = null, bool UsedAuthExemption = false)
{
    public static InviteDecision None { get; } = new(Array.Empty<Attendee>(), false);
    public IReadOnlyList<string> Reasons => WhyNot ?? [];
}

public sealed record ReminderEvent(
    string DedupeKey, ItemKind Kind, string Subject,
    DateTime Start, DateTime End, bool IsAllDay, string TimeZone,
    EventShowAs ShowAs, int ReminderMinutesBeforeStart,
    IReadOnlyList<string> Categories, string Body, string? Location,
    IReadOnlyList<Attendee> Attendees,
    bool ReminderOn = true);   // false when the appointment has already started, so a reminder could only be overdue

public sealed record CalendarWriteResult(CalendarWriteStatus Status, string? EventId);

public static class ReasonCodes
{
    public const string Shape = "SHAPE";
    public const string DateTextMissing = "DATE_TEXT_MISSING";
    public const string DateTextMismatch = "DATE_TEXT_MISMATCH";
    public const string DateRange = "DATE_RANGE";
    public const string AmountMissing = "AMOUNT_MISSING";
    public const string RefMissing = "REF_MISSING";
    public const string Truncated = "TRUNCATED";
    public const string AllDayRange = "ALL_DAY_RANGE";
    public const string SenderAuthFailed = "SENDER_AUTH_FAILED";
    public const string LowConfidence = "LOW_CONFIDENCE";
    public const string MidConfidence = "MID_CONFIDENCE";
}
