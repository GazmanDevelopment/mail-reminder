namespace MailReminder.Core;

public interface IMailSource
{
    string AccountId { get; }
    IAsyncEnumerable<MailItem> GetNewMessagesAsync(CancellationToken ct);
    Task CommitCheckpointAsync(CancellationToken ct);   // only after the batch is final
}

public interface IExtractor
{
    Task<ExtractionResult> ExtractAsync(ExtractionInput input, CancellationToken ct);
}

public interface IItemValidator
{
    ValidationOutcome Validate(ExtractedItem item, MailItem source);  // Accepted | Review | Rejected + reasons
}

public interface IInvitePolicy
{
    IReadOnlyList<Attendee> Resolve(ValidatedItem item, MailItem source);  // addresses from config only
    InviteDecision Decide(ValidatedItem item, MailItem source);
}

public interface ICalendarSink
{
    Task<CalendarWriteResult> CreateAsync(ReminderEvent evt, CancellationToken ct);  // idempotent
    /// <summary>Read-only: the events in the owner's calendar between the two instants (id and subject only, cancelled ones left out).</summary>
    Task<IReadOnlyList<ExistingEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

/// <summary>Start-up and per-cycle checks on the model host (Ollama).</summary>
public interface IModelHost
{
    /// <summary>Throws if the configured model tag is not installed. A typo must not look like an outage.</summary>
    Task EnsureModelInstalledAsync(CancellationToken ct);

    /// <summary>Loads the model into memory (no messages sent) and returns how long that took.</summary>
    Task<TimeSpan> WarmAsync(CancellationToken ct);

    /// <summary>
    /// Called by a cycle before it warms the model. Throws <see cref="ModelHeldBackException"/> when another model is loaded and the cycle
    /// should wait for it (only when <c>Ollama.YieldToOtherModels</c> is on). Never called by the CLI, which always loads the model.
    /// </summary>
    Task YieldIfBusyAsync(CancellationToken ct) => Task.CompletedTask;
}
