using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

public sealed record CycleSummary(int Processed, IReadOnlyDictionary<MessageOutcome, int> ByOutcome, int AccountsFailed, bool Aborted, bool HeldBack = false);

/// <summary>
/// One polling cycle across every mail source. A source's checkpoint only advances once every message it
/// returned has reached a final outcome, so delivery is at-least-once and the message log absorbs repeats.
/// </summary>
public sealed class CycleRunner(
    IEnumerable<IMailSource> sources,
    MailPipeline pipeline,
    IStateStore store,
    IModelHost modelHost,
    IAlertNotifier alerts,
    IOptions<WorkerOptions> worker,
    IOptions<RetentionOptions> retention,
    TimeProvider clock,
    ILogger<CycleRunner> log,
    PollTracker? polls = null)
{
    public const int UnauthorizedAlertThreshold = 3;
    public const int OutageAlertThreshold = 3;
    public const int FailureAlertThreshold = 3;
    /// <summary>
    /// A calendar write that keeps failing transiently for the same message, cycle after cycle, is probably that message and not an
    /// outage. After this many cycles in a row it starts counting attempts, so it can be parked and stop blocking the account.
    /// </summary>
    public const int TransientFailuresBeforeAttempts = 6;
    public static readonly TimeSpan AlertCooldown = TimeSpan.FromHours(6);

    private readonly Dictionary<string, int> _unauthorizedRuns = [];
    private readonly Dictionary<string, int> _failureRuns = [];
    private readonly Dictionary<(string Account, string Message), int> _transientStreak = [];
    private readonly Dictionary<string, DateTimeOffset> _lastAlert = [];
    private bool _modelVerified;
    private int _abortedInARow;

    public async Task<CycleSummary> RunOnceAsync(CancellationToken ct)
    {
        var w = worker.Value;
        // DryRun defaults to true. Calendar writes happen only when the config says DryRun is false.
        var state = new PipelineState(dryRun: w.DryRun);
        if (!w.DryRun) log.LogWarning("LIVE: calendar writes are ON for this cycle (Worker.DryRun is false).");

        var byOutcome = new Dictionary<MessageOutcome, int>();
        var processed = 0; var accountsFailed = 0; var aborted = false; var heldBack = false;

        // Until it has been seen once, check the model tag every cycle: a typo must stop the app with a clear message
        // (ModelNotInstalledException propagates), and an unreachable host just counts as an outage.
        if (!_modelVerified)
        {
            try { await modelHost.EnsureModelInstalledAsync(ct); _modelVerified = true; }
            catch (ExtractorUnavailableException ex)
            {
                log.LogWarning("Cannot check the model yet ({Message}).", ex.Message);
                aborted = true;
            }
        }

        foreach (var source in aborted ? [] : sources)
        {
            ct.ThrowIfCancellationRequested();
            WriteHeartbeat();
            try
            {
                processed += await RunSourceAsync(source, state, byOutcome, ct);
                polls?.RecordSuccess(source.AccountId);
                _unauthorizedRuns.Remove(source.AccountId);
                _failureRuns.Remove(source.AccountId);
            }
            catch (ModelHeldBackException ex)
            {
                // A choice, not an outage: another model is loaded in Ollama. This account's mail that needs the model stays pending and its
                // checkpoint stays put, and the next cycle looks again. The poll itself worked, so the account is not stale. The other accounts
                // carry on: anything that needs no model (native invites, filtered mail) is still dealt with, and anything that does is held for
                // the same reason without asking Ollama again. Not "aborted", so it does not count towards the outage alert and purge still runs.
                if (!heldBack) log.LogInformation("Held back: {Message}. Messages stay pending.", ex.Message);
                heldBack = true;
                polls?.RecordSuccess(source.AccountId);
                _unauthorizedRuns.Remove(source.AccountId);
                _failureRuns.Remove(source.AccountId);
            }
            catch (ExtractorUnavailableException ex)
            {
                // Ollama is down or busy: nothing is recorded, the checkpoint stays put, the next cycle retries.
                log.LogWarning("Extractor unavailable ({Message}). Stopping this cycle; messages stay pending.", ex.Message);
                aborted = true;
                break;
            }
            catch (ReauthenticationRequiredException ex)
            {
                accountsFailed++;
                polls?.RecordFailure(source.AccountId);
                log.LogError("Account {Account} needs to sign in again (invalid_grant).", source.AccountId);
                await AlertAsync($"reauth:{source.AccountId}", $"Sign in again: {source.AccountId}",
                    $"'{source.AccountId}' needs a person to sign in again. {ex.Message}", AlertPriority.High, ct);
            }
            catch (SourceUnauthorizedException ex)
            {
                accountsFailed++;
                polls?.RecordFailure(source.AccountId);
                var runs = _unauthorizedRuns.GetValueOrDefault(source.AccountId) + 1;
                _unauthorizedRuns[source.AccountId] = runs;
                log.LogError("Account {Account} was refused (401) after a token refresh, {Runs} cycles in a row.", source.AccountId, runs);
                if (runs >= UnauthorizedAlertThreshold)
                    await AlertAsync($"401:{source.AccountId}", $"Access refused: {source.AccountId}", ex.Message, AlertPriority.High, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Includes HTTP timeouts, which surface as TaskCanceledException. Only a real shutdown stops the cycle.
                accountsFailed++;
                polls?.RecordFailure(source.AccountId);
                log.LogError("Account {Account}: cycle failed ({Type}: {Message})", source.AccountId, ex.GetType().Name, ex.Message);
                var runs = _failureRuns.GetValueOrDefault(source.AccountId) + 1;
                _failureRuns[source.AccountId] = runs;
                if (runs >= FailureAlertThreshold)
                    await AlertAsync($"failing:{source.AccountId}", $"Account keeps failing: {source.AccountId}",
                        $"'{source.AccountId}' has failed {runs} cycles in a row ({ex.GetType().Name}). Nothing is lost: its messages are retried each cycle.", AlertPriority.Default, ct);
            }
        }

        WriteHeartbeat();

        if (aborted && ++_abortedInARow >= OutageAlertThreshold)
            await AlertAsync("ollama-outage", "Ollama unavailable",
                $"The extraction model has been unreachable for {_abortedInARow} cycles in a row. Mail is waiting and nothing is lost, but nothing is processed until it is back.", AlertPriority.High, ct);
        if (!aborted) _abortedInARow = 0;

        if (!aborted) await PurgeAsync(ct);
        log.LogInformation("Cycle done: {Processed} messages, {Failed} accounts failed{Aborted}", processed, accountsFailed, aborted ? ", aborted" : heldBack ? ", held back" : "");
        return new CycleSummary(processed, byOutcome, accountsFailed, aborted, heldBack);
    }

    private async Task<int> RunSourceAsync(IMailSource source, PipelineState state, Dictionary<MessageOutcome, int> byOutcome, CancellationToken ct)
    {
        var max = worker.Value.MaxMessagesPerCycle;
        var processed = 0; var allFinal = true; var capped = false;

        await foreach (var mail in source.GetNewMessagesAsync(ct))
        {
            var existing = await store.GetMessageAsync(mail.AccountId, mail.MessageId, ct);
            if (existing is { IsFinal: true }) continue;       // already dealt with: absorbs at-least-once repeats

            if (processed >= max) { capped = true; break; }
            MessageCommit commit;
            var streakKey = (mail.AccountId, mail.MessageId);
            try
            {
                commit = await pipeline.ProcessAsync(mail, state, existing?.Attempts ?? 0, ct);
                _transientStreak.Remove(streakKey);
            }
            catch (CalendarWriteException ex) when (ex.Transient)
            {
                var streak = _transientStreak.GetValueOrDefault(streakKey) + 1;
                _transientStreak[streakKey] = streak;
                if (streak <= TransientFailuresBeforeAttempts) throw;   // looks like an outage: stop, keep everything pending
                log.LogWarning("Message {Account}/{Id}: the calendar has refused it {Streak} cycles in a row, counting an attempt", mail.AccountId, Ids.Short(mail.MessageId), streak);
                commit = new MessageCommit(new ProcessedMessage(mail.AccountId, mail.MessageId, MessageOutcome.Error, (existing?.Attempts ?? 0) + 1, nameof(CalendarWriteException)), mail.ReceivedAt, []).WithDetailsFrom(mail);
            }
            await store.CommitMessageAsync(commit, ct);
            processed++;
            WriteHeartbeat();
            byOutcome[commit.Message.Outcome] = byOutcome.GetValueOrDefault(commit.Message.Outcome) + 1;

            if (commit.Message.Outcome == MessageOutcome.Error)
            {
                if (commit.Message.IsFinal)
                    await AlertAsync($"parked:{mail.AccountId}:{Ids.Short(mail.MessageId)}", "Message parked",
                        $"Message {Ids.Short(mail.MessageId)} in '{mail.AccountId}' failed {commit.Message.Attempts} times and was parked.", AlertPriority.Default, ct);
                else allFinal = false;
            }
        }

        if (!capped && allFinal) await source.CommitCheckpointAsync(ct);
        else log.LogInformation("Account {Account}: checkpoint not advanced ({Reason})", source.AccountId, capped ? "cycle limit reached" : "a message needs a retry");
        return processed;
    }

    /// <summary>Written at the end of every cycle and after every account and message, so a long first backfill still looks alive.</summary>
    private void WriteHeartbeat()
    {
        try { Heartbeat.Write(worker.Value.HeartbeatPath, clock.GetUtcNow()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogError("Could not write the heartbeat file ({Type}).", ex.GetType().Name);
        }
    }

    private async Task PurgeAsync(CancellationToken ct)
    {
        try
        {
            var n = await store.PurgeAsync(clock.GetUtcNow(), retention.Value.ExtractionDays, retention.Value.MessageLogDays, retention.Value.GetEffectiveMessageDetailDays(), ct);
            if (n > 0) log.LogInformation("Retention removed {Rows} old rows", n);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Retention cleanup failed ({Type})", ex.GetType().Name);
        }
    }

    /// <summary>Sends an alert at most once per cooldown per key, so a stuck account doesn't ping every 10 minutes.</summary>
    private async Task AlertAsync(string key, string title, string message, AlertPriority priority, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_lastAlert.TryGetValue(key, out var last) && now - last < AlertCooldown) return;
        try
        {
            await alerts.SendAsync(title, message, priority, ct);
            _lastAlert[key] = now;   // only a delivered alert starts the cooldown, so a failed one is retried next cycle
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Alert could not be sent ({Type}); will try again next cycle", ex.GetType().Name);
        }
    }
}
