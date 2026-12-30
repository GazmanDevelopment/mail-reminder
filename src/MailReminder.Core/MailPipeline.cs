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
    /// <summary>Set when Ollama has another model loaded and this cycle chose to wait. Decided once per cycle, so every account is held for the same reason and the held-back count goes up once per cycle.</summary>
    public string? HeldBackReason { get; set; }
}

/// <summary>
/// One message through the pipeline: skip native invites, pre-filter, extract, validate, dedupe, invite policy,
/// event shape. In dry-run it only produces the rows to save and never touches a calendar. In live mode every
/// calendar write goes through <see cref="ICalendarSink"/>, which is idempotent, and no invites are sent.
/// </summary>
public sealed class MailPipeline(
    IExtractor extractor,
    IModelHost modelHost,
    IItemValidator validator,
    IInvitePolicy invitePolicy,
    EventBuilder eventBuilder,
    ICalendarSink calendar,
    IStateStore store,
    IOptions<FiltersOptions> filters,
    IOptions<OllamaOptions> ollama,
    IOptions<WorkerOptions> worker,
    IOptions<InviteesOptions> invitees,
    IOptions<CalendarOptions> calendarOptions,
    TimeProvider clock,
    ILogger<MailPipeline> log)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly TimeZoneInfo _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);

    /// <summary>The roles that may actually be added to an event, from <c>Invitees.*.Enabled</c>. Everything else is only recorded.</summary>
    private bool IsEnabled(InviteRole role) => role switch
    {
        InviteRole.Spouse => invitees.Value.Spouse.Enabled,
        InviteRole.Work => invitees.Value.Work.Enabled,
        _ => false,
    };

    /// <summary>
    /// Extractor outages (<see cref="ExtractorUnavailableException"/>) are not caught: the message stays pending.
    /// Other extraction failures become an Error outcome with one more attempt used.
    /// </summary>
    public async Task<MessageCommit> ProcessAsync(MailItem mail, PipelineState state, int priorAttempts, CancellationToken ct)
    {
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
            if (state.HeldBackReason is not null) throw new ModelHeldBackException(state.HeldBackReason);
            try { await modelHost.YieldIfBusyAsync(ct); }   // may hold the cycle: another model is loaded and Ollama.YieldToOtherModels is on
            catch (ModelHeldBackException ex) { state.HeldBackReason = ex.Message; throw; }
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
            return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, MessageOutcome.Error, attempts, ex.GetType().Name), mail.ReceivedAt, []).WithDetailsFrom(mail);
        }

        if (extraction.Items.Count == 0) return Done(mail, MessageOutcome.NoItems);

        try
        {
            return await CommitAsync(mail, extraction, id, state, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ExtractorUnavailableException
                                      and not ReauthenticationRequiredException and not SourceUnauthorizedException
                                      and not CalendarWriteException { Transient: true })
        {
            // A bad item (a date the event builder cannot shape, a validator bug) must park this one message, not stall the account.
            var attempts = priorAttempts + 1;
            log.LogWarning("Message {Account}/{Id}: processing failed ({Type}), attempt {Attempts}", mail.AccountId, id, ex.GetType().Name, attempts);
            return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, MessageOutcome.Error, attempts, ex.GetType().Name), mail.ReceivedAt, []).WithDetailsFrom(mail);
        }
    }

    private async Task<MessageCommit> CommitAsync(MailItem mail, ExtractionResult extraction, string id, PipelineState state, CancellationToken ct)
    {
        var (text, _) = SourceText.Build(mail, ollama.Value.MaxInputChars);
        var items = new List<ItemCommit>();
        var written = false; var review = false;
        var index = 0;
        var createdInThisMessage = new Dictionary<string, (string? EventId, IReadOnlyList<InviteRole>? Invited)>();   // dedupe key -> event id, so two items for one bill make one event
        var seenInThisMessage = new List<(string Key, ItemMatch Match, string? EventId)>();   // for repeats inside one email, in shadow mode too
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
                var accepted = validated.Status == ValidationStatus.Accepted;
                // The roles the policy resolved are always recorded, so shadow review shows who would be invited. Only roles switched on in
                // config are added to a real event. The builder keeps the event owner-only (no attendees, normal body) otherwise.
                var roles = accepted ? decision.Attendees.Select(a => a.Role).ToList() : [];
                // A role that is resolved but switched off turns into the "Suggested: invite ..." note, so the owner can add them by hand.
                var spouseResolvedButOff = decision.Attendees.Any(a => a.Role == InviteRole.Spouse) && !IsEnabled(InviteRole.Spouse);
                var effective = state.DryRun ? decision
                    : new InviteDecision(decision.Attendees.Where(a => IsEnabled(a.Role)).ToList(), decision.SuggestSpouse || spouseResolvedButOff, decision.SuggestWhy);
                if (decision.UsedAuthExemption)
                    log.LogInformation("Message {Account}/{Id}: the sender is on AuthExemptSenders and its authentication result was unknown, so it was accepted as verified", mail.AccountId, id);
                var evt = eventBuilder.Build(validated, mail, effective);   // built in shadow mode too, so a bad item surfaces now

                string? eventId = null;
                IReadOnlyList<InviteRole>? invited = null;

                // Is this the same thing as one already handled? An exact repeat (same dedupe key) goes down the normal path below and is only
                // labelled. A probable repeat (a confirmation after a booking, the same bill worded differently) writes nothing at all.
                var match = DuplicateMatcher.For(validated);
                string? duplicateOf = null;
                DuplicateHit? similar = null;
                if (accepted)
                {
                    var known = await store.GetReminderAsync(evt.DedupeKey, ct);
                    var exactRepeat = seenInThisMessage.Any(s => s.Key == evt.DedupeKey)
                        || (known is { Status: ReminderStatus.Created or ReminderStatus.Shadow } && (state.DryRun || known.IsWritten));
                    if (exactRepeat) duplicateOf = evt.DedupeKey;
                    else similar = await FindSimilarAsync(mail, id, evt, match, state, seenInThisMessage, ct);
                }

                if (similar is not null)
                {
                    duplicateOf = similar.Key;
                    eventId = similar.EventId;
                    seenInThisMessage.Add((evt.DedupeKey, match, eventId));
                    log.LogInformation("Message {Account}/{Id}: item {Index} repeats an earlier {Source}, nothing written", mail.AccountId, id, index - 1, similar.Key == CalendarKey ? "calendar event" : "reminder");
                }
                else if (!state.DryRun)
                {
                    if (createdInThisMessage.TryGetValue(evt.DedupeKey, out var already)) (eventId, invited) = already;
                    else
                    {
                        var known = await store.GetReminderAsync(evt.DedupeKey, ct);   // step 1 of the idempotent write
                        if (known?.GraphEventId is { } existingId) eventId = existingId;
                        else
                        {
                            var write = await calendar.CreateAsync(evt, ct);   // steps 2 to 3, inside the sink
                            eventId = write.EventId;
                            // Only a freshly created event sends invitations. One that already existed sent nothing now.
                            if (write.Status == CalendarWriteStatus.Created)
                            {
                                invited = evt.Attendees.Select(a => a.Role).Distinct().ToList();
                                if (invited.Count > 0) log.LogInformation("Message {Account}/{Id}: invited {Roles}", mail.AccountId, id, string.Join(", ", invited));
                            }
                        }
                        createdInThisMessage[evt.DedupeKey] = (eventId, invited);
                    }
                }

                var status = !accepted ? ReminderStatus.Review : state.DryRun ? ReminderStatus.Shadow : ReminderStatus.Created;
                if (similar is null)
                {
                    reminder = new ReminderCommit(evt.DedupeKey, status, roles, eventId, invited, match, accepted ? decision.SuggestWhy : SuggestReason.None);
                    if (accepted && !seenInThisMessage.Any(s => s.Key == evt.DedupeKey)) seenInThisMessage.Add((evt.DedupeKey, match, eventId));
                }
                if (accepted) written = true; else review = true;
                extractionRow = extractionRow with { DuplicateOf = duplicateOf };
            }
            items.Add(new ItemCommit(extractionRow, reminder));
        }

        var message = written ? (state.DryRun ? MessageOutcome.Shadow : MessageOutcome.Written)
                    : review ? MessageOutcome.Review
                    : MessageOutcome.Rejected;
        log.LogInformation("Message {Account}/{Id}: {Outcome} ({Items} items)", mail.AccountId, id, message, items.Count);
        return new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, message, 0, null), mail.ReceivedAt, items).WithDetailsFrom(mail);
    }

    private const string CalendarKey = "calendar";

    private sealed record DuplicateHit(string Key, string? EventId);

    /// <summary>
    /// Looks for something the new item probably repeats, cheapest first: an earlier item in this email, an earlier reminder in the database,
    /// then (only when calendar writes are on) an event already in the calendar. In shadow mode a repeat of a shadow row counts, so the review
    /// shows what going live would do. When live, only a reminder whose event really exists counts, so a shadow-period row never blocks the event.
    /// A failure reading the calendar is logged and ignored: the write that follows is idempotent, so the worst case is the old behaviour.
    /// </summary>
    private async Task<DuplicateHit?> FindSimilarAsync(MailItem mail, string id, ReminderEvent evt, ItemMatch match, PipelineState state,
        List<(string Key, ItemMatch Match, string? EventId)> seen, CancellationToken ct)
    {
        var options = calendarOptions.Value;
        var window = options.DuplicateWindowMinutes;

        foreach (var s in seen)
            if (s.Key != evt.DedupeKey && DuplicateMatcher.Similar(match, s.Match, window)) return new DuplicateHit(s.Key, s.EventId);

        var (from, to) = DuplicateMatcher.AtRange(match, window);
        var candidates = await store.GetReminderCandidatesAsync(match.Kind, from, to, ct);
        var stored = candidates
            .Where(c => c.DedupeKey != evt.DedupeKey && (state.DryRun || c.IsWritten) && DuplicateMatcher.Similar(match, c.Match, window))
            .OrderByDescending(c => c.IsWritten)
            .FirstOrDefault();
        if (stored is not null) return new DuplicateHit(stored.DedupeKey, stored.GraphEventId);

        if (state.DryRun || !options.CheckCalendarForDuplicates || match.Kind != ItemKind.Appointment || match.Party.Length == 0) return null;
        try
        {
            var start = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(evt.Start, DateTimeKind.Unspecified), _tz);
            var events = await calendar.ListEventsAsync(new DateTimeOffset(start.AddMinutes(-window), TimeSpan.Zero), new DateTimeOffset(start.AddMinutes(window + 1), TimeSpan.Zero), ct);
            // An event carrying this item's own key is the app's earlier write of this very item: the idempotent write below finds it, so it is not a repeat.
            var found = events.FirstOrDefault(e => e.Key != evt.DedupeKey && DuplicateMatcher.SubjectMentions(e.Subject, match.Party));
            return found is null ? null : new DuplicateHit(CalendarKey, found.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Message {Account}/{Id}: could not check the calendar for a repeat ({Type}); carrying on", mail.AccountId, id, ex.GetType().Name);
            return null;
        }
    }

    private static MessageCommit Done(MailItem mail, MessageOutcome outcome) =>
        new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, outcome, 0, null), mail.ReceivedAt, []).WithDetailsFrom(mail);
}
