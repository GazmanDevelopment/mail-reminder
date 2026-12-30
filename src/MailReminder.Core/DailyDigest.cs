using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

/// <summary>When each account last finished a poll without failing. Kept in memory: it describes this process.</summary>
public sealed class PollTracker(TimeProvider clock)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSuccess = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failing = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _started = clock.GetUtcNow();

    public void RecordSuccess(string accountId)
    {
        lock (_lock) { _lastSuccess[accountId] = clock.GetUtcNow(); _failing.Remove(accountId); }
    }

    /// <summary>The account's most recent poll failed. It stays flagged until a poll succeeds.</summary>
    public void RecordFailure(string accountId)
    {
        lock (_lock) _failing.Add(accountId);
    }

    /// <summary>Accounts whose last success is older than <paramref name="limit"/>, or whose latest poll failed. One that has not succeeded since the app started counts from the start.</summary>
    public IReadOnlyList<StaleAccount> Stale(IEnumerable<string> accountIds, TimeSpan limit)
    {
        var now = clock.GetUtcNow();
        var stale = new List<StaleAccount>();
        lock (_lock)
        {
            foreach (var id in accountIds)
            {
                var has = _lastSuccess.TryGetValue(id, out var last);
                var age = now - (has ? last : _started);
                var failing = _failing.Contains(id);
                if (age > limit || failing) stale.Add(new StaleAccount(id, age, SinceStart: !has, Failing: failing));
            }
        }
        return stale;
    }
}

public sealed record StaleAccount(string AccountId, TimeSpan Age, bool SinceStart, bool Failing = false);

/// <summary>
/// One short message a day through the alert notifier: what happened in the last 24 hours, what is waiting for a person, and any
/// account that has not been polled lately. It carries counts and account names from the configuration, never email content.
/// </summary>
public sealed class DailyDigest(
    IStateStore store,
    IAlertNotifier notifier,
    IEnumerable<IMailSource> sources,
    PollTracker polls,
    IOptions<AlertsOptions> alerts,
    IOptions<WorkerOptions> worker,
    TimeProvider clock,
    ILogger<DailyDigest> log,
    ModelBackoff? backoff = null)
{
    /// <summary>The checkpoint row holding the local date of the last digest, so a restart never sends a second one.</summary>
    public const string MarkerKey = "digest:daily";

    /// <summary>Sends today's digest if it is due and has not been sent. Returns true when one was sent. Never throws for a send failure.</summary>
    public async Task<bool> MaybeSendAsync(CancellationToken ct)
    {
        var o = alerts.Value;
        if (!o.DigestEnabled) return false;

        var now = clock.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone));
        var due = TimeOnly.ParseExact(o.DigestTime, "HH:mm", CultureInfo.InvariantCulture);
        if (TimeOnly.FromDateTime(local.DateTime) < due) return false;

        var today = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            if ((await store.GetCheckpointAsync(MarkerKey, ct))?.Value == today) return false;

            var stats = await store.GetDigestStatsAsync(now.AddHours(-24), now.AddDays(-o.ReviewWindowDays), ct);
            var stale = polls.Stale(sources.Select(s => s.AccountId), TimeSpan.FromMinutes(o.StaleAfterMinutes));
            var title = $"Mail reminder digest {local.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}";
            await notifier.SendAsync(title, Compose(stats, stale, o, worker.Value.DryRun, backoff?.Since(now.AddHours(-24)) ?? (0, 0)), stale.Count > 0 ? AlertPriority.High : AlertPriority.Default, ct);
            await store.SetCheckpointAsync(MarkerKey, new Checkpoint("digest", today), ct);
            log.LogInformation("Daily digest sent for {Date}", today);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Daily digest could not be sent ({Type}); will try again next cycle", ex.GetType().Name);
            return false;
        }
    }

    public static string Compose(DigestStats stats, IReadOnlyList<StaleAccount> stale, AlertsOptions o, bool dryRun, (int HeldBack, int Forced) ollama = default)
    {
        var sb = new StringBuilder();
        var total = stats.Outcomes.Values.Sum();
        sb.Append("Last 24 hours: ").Append(total).Append(total == 1 ? " message" : " messages").AppendLine();
        if (total > 0)
            sb.Append("  ").AppendLine(string.Join(", ", Enum.GetValues<MessageOutcome>()
                .Where(k => stats.Outcomes.GetValueOrDefault(k) > 0)
                .Select(k => $"{k} {stats.Outcomes[k]}")));
        sb.Append("Waiting for review: ").Append(stats.ReviewWaiting).Append(" (last ").Append(o.ReviewWindowDays).AppendLine(" days)");
        if (stats.Parked > 0) sb.Append("Parked after repeated failures: ").AppendLine(stats.Parked.ToString(CultureInfo.InvariantCulture));

        if (stale.Count == 0) sb.AppendLine($"Accounts: all polled within the last {Describe(TimeSpan.FromMinutes(o.StaleAfterMinutes))}");
        else
        {
            sb.AppendLine($"ACCOUNTS NEEDING ATTENTION (no successful poll for over {Describe(TimeSpan.FromMinutes(o.StaleAfterMinutes))}, or failing now):");
            foreach (var s in stale)
                sb.Append("  ").Append(s.AccountId).Append(": ")
                  .AppendLine((s.SinceStart ? $"no successful poll since the app started {Describe(s.Age)} ago" : $"last success {Describe(s.Age)} ago") + (s.Failing ? ", failing now" : ""));
        }
        if (ollama.HeldBack > 0 || ollama.Forced > 0)
            sb.AppendLine($"Ollama was busy with another model: {ollama.HeldBack} {(ollama.HeldBack == 1 ? "cycle" : "cycles")} held back, our model loaded anyway {ollama.Forced} {(ollama.Forced == 1 ? "time" : "times")} (counted since the app started)");
        sb.Append(dryRun ? "Mode: shadow, no calendar writes" : "Mode: live");
        return sb.ToString().Replace("\r\n", "\n");   // the same text on every platform
    }

    private static string Describe(TimeSpan t) =>
        t.TotalHours >= 48 ? $"{(int)t.TotalDays} days"
        : t.TotalMinutes >= 120 ? $"{(int)t.TotalHours} hours"
        : t.TotalMinutes >= 60 ? "1 hour"
        : $"{Math.Max(1, (int)t.TotalMinutes)} minutes";
}
