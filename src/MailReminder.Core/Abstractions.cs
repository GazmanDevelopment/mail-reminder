namespace MailReminder.Core;

// ---------------- exceptions the cycle runner reacts to ----------------

/// <summary>The configured model tag is not installed on the model host. A typo must stop the app with a clear message.</summary>
public sealed class ModelNotInstalledException(string model, IReadOnlyList<string> available)
    : Exception($"Model '{model}' is not installed on the Ollama host. Installed: {(available.Count == 0 ? "(none)" : string.Join(", ", available))}.")
{
    public string Model { get; } = model;
    public IReadOnlyList<string> Available { get; } = available;
}

/// <summary>The extractor (Ollama) is unreachable or timed out. Messages stay pending and are retried next cycle.</summary>
public class ExtractorUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The worker chose to wait because another model is loaded in Ollama (Ollama.YieldToOtherModels). Not an outage: the cycle stops, mail stays
/// pending and nothing is lost, but it does not count towards the "Ollama unavailable" alert.
/// </summary>
public sealed class ModelHeldBackException(string message) : ExtractorUnavailableException(message);

/// <summary>The extractor answered, but not with usable output (even after its own retry). The message is marked Error.</summary>
public class ExtractionFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A calendar write failed. Transient means the calendar service is unwell (throttling, 5xx, network): the message stays
/// pending and is retried next cycle. Otherwise the request itself was refused and the message counts an attempt.
/// </summary>
public sealed class CalendarWriteException(string message, bool transient, Exception? inner = null) : Exception(message, inner)
{
    public bool Transient { get; } = transient;
}

/// <summary>The refresh token is gone or revoked (invalid_grant). The person must sign in again.</summary>
public sealed class ReauthenticationRequiredException(string accountId, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string AccountId { get; } = accountId;
}

/// <summary>The mail service kept answering 401 after a token refresh.</summary>
public sealed class SourceUnauthorizedException(string accountId, string message) : Exception(message)
{
    public string AccountId { get; } = accountId;
}

/// <summary>A source that can fetch one message again by its id (for the `replay` command).</summary>
public interface IReplayableSource
{
    string AccountId { get; }
    Task<MailItem?> GetMessageAsync(string messageId, CancellationToken ct);
}

// ---------------- small services ----------------

public enum AlertPriority { Low, Default, High }

public interface IAlertNotifier
{
    Task SendAsync(string title, string message, AlertPriority priority, CancellationToken ct);
}

/// <summary>Reads named secrets (files in the secrets folder). Never environment variables.</summary>
public interface ISecretProvider
{
    string? Get(string name);
}

// ---------------- state store ----------------

public sealed record Checkpoint(string Kind, string Value);

public sealed record ProcessedMessage(string AccountId, string MessageId, MessageOutcome Outcome, int Attempts, string? LastError)
{
    public const int MaxAttempts = 3;

    /// <summary>Final means never looked at again: any outcome except Error, or an Error that has used its attempts.</summary>
    public bool IsFinal => Outcome != MessageOutcome.Error || Attempts >= MaxAttempts;
}

public enum ReminderStatus { Shadow, Created, Review, Failed }

public sealed record ExtractionRecord(
    int ItemIndex, string Model, string PromptVersion, string RawJson, string? SourceExcerpt,
    ValidationStatus Validation, IReadOnlyList<string> Reasons,
    string? DuplicateOf = null);   // the dedupe key of the earlier reminder this item repeats ("calendar" for an event already in the calendar); shown on the web page

/// <summary>
/// <see cref="GraphEventId"/> is set only when a calendar event exists for this reminder (written now, or found already
/// there). <see cref="Attendees"/> are the roles the invite policy resolved; no invites are sent until phase 6.
/// </summary>
public sealed record ReminderCommit(string DedupeKey, ReminderStatus Status, IReadOnlyList<InviteRole> Attendees, string? GraphEventId = null,
    IReadOnlyList<InviteRole>? Invited = null,   // Invited: the roles this write really put on a new event. Null when nothing was written now.
    ItemMatch? Match = null,                     // what later emails are compared with to spot a repeat
    SuggestReason SuggestWhy = SuggestReason.None);   // why the spouse was only suggested (sender not trusted or not verified), for the web page

/// <summary>What the store knows about a dedupe key. <see cref="IsWritten"/> is false for a shadow row.</summary>
public sealed record ReminderRecord(string DedupeKey, ReminderStatus Status, string? GraphEventId)
{
    public bool IsWritten => GraphEventId is not null;
}

public sealed record ItemCommit(ExtractionRecord Extraction, ReminderCommit? Reminder);

/// <summary>Everything one message produced. Saved in one transaction, so a crash can never leave half of it behind.</summary>
/// <summary>
/// <paramref name="SenderDomain"/> is the domain of the From address. <paramref name="SenderDisplay"/> ("Name &lt;address&gt;") and
/// <paramref name="Subject"/> are cleaned and shortened by <see cref="MessageDetails"/>; they are for the web page only and retention
/// blanks them after <c>Retention.MessageDetailDays</c>. Never logged.
/// </summary>
public sealed record MessageCommit(
    ProcessedMessage Message, DateTimeOffset ReceivedAt, IReadOnlyList<ItemCommit> Items, string? SenderDomain = null,
    string? SenderDisplay = null, string? Subject = null)
{
    /// <summary>Fills in the sender's domain, the sender and the subject from the message itself.</summary>
    public MessageCommit WithDetailsFrom(MailItem mail) => this with
    {
        SenderDomain = SenderDomains.Of(mail.FromAddress),
        SenderDisplay = MessageDetails.Sender(mail.FromName, mail.FromAddress),
        Subject = MessageDetails.Subject(mail.Subject),
    };
}

public sealed record CommitResult(int RemindersAdded, int DuplicateReminders);

public interface IStateStore
{
    Task<Checkpoint?> GetCheckpointAsync(string accountId, CancellationToken ct);
    Task SetCheckpointAsync(string accountId, Checkpoint checkpoint, CancellationToken ct);
    Task<ProcessedMessage?> GetMessageAsync(string accountId, string messageId, CancellationToken ct);
    Task<CommitResult> CommitMessageAsync(MessageCommit commit, CancellationToken ct);
    Task<ReminderRecord?> GetReminderAsync(string dedupeKey, CancellationToken ct);
    /// <summary>
    /// Earlier Created or Shadow reminders of this kind whose <see cref="ItemMatch.At"/> lies in [<paramref name="atFrom"/>, <paramref name="atTo"/>]
    /// (compared as text; both formats sort in time order). Reminders saved before v0.9.0 carry no match data and are not returned.
    /// </summary>
    Task<IReadOnlyList<ReminderMatchRecord>> GetReminderCandidatesAsync(ItemKind kind, string atFrom, string atTo, CancellationToken ct);
    /// <summary>
    /// Deletes extractions older than <paramref name="extractionDays"/> and message rows older than <paramref name="messageLogDays"/>, and
    /// blanks the subject and sender of messages processed more than <paramref name="messageDetailDays"/> ago (their row stays as the
    /// "already processed" marker). Returns the number of rows changed.
    /// </summary>
    Task<int> PurgeAsync(DateTimeOffset now, int extractionDays, int messageLogDays, int messageDetailDays, CancellationToken ct);
    /// <summary>Counts for the daily digest: messages finished since <paramref name="since"/> by outcome, and review items created since <paramref name="reviewSince"/>.</summary>
    Task<DigestStats> GetDigestStatsAsync(DateTimeOffset since, DateTimeOffset reviewSince, CancellationToken ct);
}

/// <summary>Numbers only. No email text and no ids ever reach the digest.</summary>
public sealed record DigestStats(IReadOnlyDictionary<MessageOutcome, int> Outcomes, int ReviewWaiting, int Parked);

// ---------------- paths ----------------

public sealed class StorageOptions : System.ComponentModel.DataAnnotations.IValidatableObject
{
    public const string SectionName = "Storage";
    public string DatabasePath { get; set; } = "/data/mailreminder.db";
    public string KeysDirectory { get; set; } = "/keys";
    public string SecretsDirectory { get; set; } = "/secrets";

    public IEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> Validate(System.ComponentModel.DataAnnotations.ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(DatabasePath)) yield return OptionRules.Error(nameof(DatabasePath), "DatabasePath is required.");
        if (string.IsNullOrWhiteSpace(KeysDirectory)) yield return OptionRules.Error(nameof(KeysDirectory), "KeysDirectory is required.");
        if (string.IsNullOrWhiteSpace(SecretsDirectory)) yield return OptionRules.Error(nameof(SecretsDirectory), "SecretsDirectory is required.");
    }
}

public static class Ids
{
    /// <summary>A short, stable hash of an id for logs. Message ids are logged this way, never bodies or subjects.</summary>
    public static string Short(string id) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..8];
}
