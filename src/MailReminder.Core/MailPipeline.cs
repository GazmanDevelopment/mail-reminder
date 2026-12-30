using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

/// <summary>Per-cycle state shared by the messages of one cycle.</summary>
public sealed class PipelineState(bool dryRun)
{
    public bool DryRun { get; } = dryRun;
    /// <summary>The model is loaded at most once per cycle, and only once a message needs it.</summary>
    public bool ModelWarmed { get; set; }
}

/// <summary>
/// One message through the pipeline: skip native invites, pre-filter, extract, validate, dedupe, invite policy,
/// event shape. In dry-run it only produces the rows to save. It never touches a calendar.
/// </summary>
public sealed class MailPipeline(
    IExtractor extractor,
    IModelHost modelHost,
    IItemValidator validator,
    IInvitePolicy invitePolicy,
    EventBuilder eventBuilder,
    IOptions<FiltersOptions> filters,
    IOptions<OllamaOptions> ollama,
    IOptions<WorkerOptions> worker,
    TimeProvider clock,
    ILogger<MailPipeline> log)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly TimeZoneInfo _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);

    /// <summary>
    /// Extractor outages (<see cref="ExtractorUnavailableException"/>) are not caught: the message stays pending.
    /// Other extraction failures become an Error outcome with one more attempt used.
    /// </summary>
    public async Task<MessageCommit> ProcessAsync(MailItem mail, PipelineState state, int priorAttempts, CancellationToken ct)
    {
        if (!state.DryRun) throw new InvalidOperationException("Calendar writes arrive in phase 4. Run in dry-run mode.");
        var id = Ids.Short(mail.MessageId);

        if (mail.HasCalendarPart)
        {
            log.LogInformation("Message {Account}/{Id}: native calendar invite, skipped", mail.AccountId, id);
            return Done(mail, MessageOutcome.SkippedNativeInvite);
        }

        if (!PreFilter.Passes(mail, filters.Value))
        {
            log.LogDebug("Message {Account}/{Id}: filtered out", mail.AccountId, id);
            return Done(mail, MessageOutcome.SkippedFilter);
        }

        if (!state.ModelWarmed)
        {
            await modelHost.WarmAsync(ct);   // only reached when a message needs the model
            state.ModelWarmed = true;
        }

        ExtractionResult extraction;
        try
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), _tz).DateTime);
            extraction = await extractor.ExtractAsync(new ExtractionInput(mail, today), ct);
        }
        catch (ExtractionFailedException ex)
        {
            var attempts = priorAttempts + 1;
            log.LogWarning("Message {Account}/{Id}: extraction failed ({Type}), attempt {Attempts}", mail.AccountId, id, ex.GetType().Name, attempts);
            return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, MessageOutcome.Error, attempts, ex.GetType().Name), mail.ReceivedAt, []);
        }

        if (extraction.Items.Count == 0) return Done(mail, MessageOutcome.NoItems);

        try
        {
            return Commit(mail, extraction, id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ExtractorUnavailableException)
        {
            // A bad item (a date the event builder cannot shape, a validator bug) must park this one message, not stall the account.
            var attempts = priorAttempts + 1;
            log.LogWarning("Message {Account}/{Id}: processing failed ({Type}), attempt {Attempts}", mail.AccountId, id, ex.GetType().Name, attempts);
            return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, MessageOutcome.Error, attempts, ex.GetType().Name), mail.ReceivedAt, []);
        }
    }

    private MessageCommit Commit(MailItem mail, ExtractionResult extraction, string id)
    {
        var (text, _) = SourceText.Build(mail, ollama.Value.MaxInputChars);
        var items = new List<ItemCommit>();
        var written = false; var review = false;
        var index = 0;
        foreach (var item in extraction.Items)
        {
            var outcome = validator.Validate(item, mail);
            var excerpt = Redaction.ExcerptAround(text, item.SourceDateText, 500);
            var extractionRow = new ExtractionRecord(index++, extraction.Model, extraction.PromptVersion,
                JsonSerializer.Serialize(item, Json), excerpt, outcome.Status, outcome.Reasons);

            ReminderCommit? reminder = null;
            if (outcome.Item is { } validated)
            {
                var decision = invitePolicy.Decide(validated, mail);
                var evt = eventBuilder.Build(validated, mail, decision);   // exercised in shadow mode too, so a bad item surfaces now
                var status = validated.Status == ValidationStatus.Accepted ? ReminderStatus.Shadow : ReminderStatus.Review;
                reminder = new ReminderCommit(evt.DedupeKey, status, evt.Attendees.Select(a => a.Role).ToList());
                if (status == ReminderStatus.Shadow) written = true; else review = true;
            }
            items.Add(new ItemCommit(extractionRow, reminder));
        }

        var message = written ? MessageOutcome.Shadow
                    : review ? MessageOutcome.Review
                    : MessageOutcome.Rejected;
        log.LogInformation("Message {Account}/{Id}: {Outcome} ({Items} items)", mail.AccountId, id, message, items.Count);
        return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, message, 0, null), mail.ReceivedAt, items);
    }

    private static MessageCommit Done(MailItem mail, MessageOutcome outcome) =>
        new(new ProcessedMessage(mail.AccountId, mail.MessageId, outcome, 0, null), mail.ReceivedAt, []);
}
