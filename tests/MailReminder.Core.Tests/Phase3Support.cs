using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public sealed class MutableClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class InMemoryStore : IStateStore
{
    public Dictionary<string, Checkpoint> Checkpoints { get; } = [];
    public Dictionary<(string, string), ProcessedMessage> Messages { get; } = [];
    public List<MessageCommit> Commits { get; } = [];
    public Dictionary<string, ReminderRecord> Reminders { get; } = [];
    public Dictionary<string, ReminderMatchRecord> Matches { get; } = [];
    public HashSet<string> ReminderKeys => [.. Reminders.Keys];
    public int Purges { get; private set; }
    public int ReminderRows { get; private set; }

    public Task<Checkpoint?> GetCheckpointAsync(string accountId, CancellationToken ct) => Task.FromResult(Checkpoints.GetValueOrDefault(accountId));
    public Task SetCheckpointAsync(string accountId, Checkpoint c, CancellationToken ct) { Checkpoints[accountId] = c; return Task.CompletedTask; }
    public Task<ProcessedMessage?> GetMessageAsync(string accountId, string messageId, CancellationToken ct) =>
        Task.FromResult(Messages.GetValueOrDefault((accountId, messageId)));

    public Task<CommitResult> CommitMessageAsync(MessageCommit commit, CancellationToken ct)
    {
        Commits.Add(commit);
        Messages[(commit.Message.AccountId, commit.Message.MessageId)] = commit.Message;
        int added = 0, dup = 0;
        foreach (var r in commit.Items.Select(i => i.Reminder).OfType<ReminderCommit>())
        {
            if (!Reminders.TryGetValue(r.DedupeKey, out var known))
            {
                Reminders[r.DedupeKey] = new ReminderRecord(r.DedupeKey, r.Status, r.GraphEventId); added++; ReminderRows++;
                if (r.Match is not null) Matches[r.DedupeKey] = new ReminderMatchRecord(r.DedupeKey, r.Status, r.GraphEventId, r.Match);
            }
            else if (!known.IsWritten && r.GraphEventId is not null)   // shadow row becomes real
            {
                Reminders[r.DedupeKey] = new ReminderRecord(r.DedupeKey, r.Status, r.GraphEventId); added++;
                if (Matches.TryGetValue(r.DedupeKey, out var m)) Matches[r.DedupeKey] = m with { Status = r.Status, GraphEventId = r.GraphEventId };
            }
            else dup++;
        }
        return Task.FromResult(new CommitResult(added, dup));
    }

    public Task<ReminderRecord?> GetReminderAsync(string dedupeKey, CancellationToken ct) => Task.FromResult(Reminders.GetValueOrDefault(dedupeKey));

    public int CandidateLookups { get; private set; }
    public Task<IReadOnlyList<ReminderMatchRecord>> GetReminderCandidatesAsync(ItemKind kind, string atFrom, string atTo, CancellationToken ct)
    {
        CandidateLookups++;
        return Task.FromResult<IReadOnlyList<ReminderMatchRecord>>([.. Matches.Values.Where(m =>
            m.Match.Kind == kind && string.CompareOrdinal(m.Match.At, atFrom) >= 0 && string.CompareOrdinal(m.Match.At, atTo) <= 0
            && m.Status is ReminderStatus.Created or ReminderStatus.Shadow)]);
    }

    public Task<int> PurgeAsync(DateTimeOffset now, int extractionDays, int messageLogDays, int messageDetailDays, CancellationToken ct) { Purges++; return Task.FromResult(0); }
    public DigestStats Stats { get; set; } = new(new Dictionary<MessageOutcome, int>(), 0, 0);
    public Task<DigestStats> GetDigestStatsAsync(DateTimeOffset since, DateTimeOffset reviewSince, CancellationToken ct) => Task.FromResult(Stats);
}

public sealed class FakeExtractor(Func<ExtractionInput, ExtractionResult> respond) : IExtractor
{
    public int Calls { get; private set; }
    public Task<ExtractionResult> ExtractAsync(ExtractionInput input, CancellationToken ct) { Calls++; return Task.FromResult(respond(input)); }
}

public sealed class FakeModelHost : IModelHost
{
    public int Warms { get; private set; }
    public Exception? WarmFails { get; set; }
    public Exception? EnsureFails { get; set; }
    public int Ensures { get; private set; }
    public Exception? YieldFails { get; set; }
    public int Yields { get; private set; }
    public Task YieldIfBusyAsync(CancellationToken ct)
    {
        Yields++;
        return YieldFails is null ? Task.CompletedTask : Task.FromException(YieldFails);
    }
    public Task EnsureModelInstalledAsync(CancellationToken ct)
    {
        Ensures++;
        return EnsureFails is null ? Task.CompletedTask : Task.FromException(EnsureFails);
    }
    public Task<TimeSpan> WarmAsync(CancellationToken ct)
    {
        Warms++;
        return WarmFails is null ? Task.FromResult(TimeSpan.Zero) : Task.FromException<TimeSpan>(WarmFails);
    }
}

/// <summary>Records every event it is asked to write. <see cref="Existing"/> simulates an event already in the calendar.</summary>
public sealed class FakeSink : ICalendarSink
{
    public List<ReminderEvent> Calls { get; } = [];
    public List<ReminderEvent> Created { get; } = [];
    public Exception? Fail { get; set; }
    public Func<ReminderEvent, string?>? Existing { get; set; }
    /// <summary>What is "already in the calendar" for the duplicate check.</summary>
    public List<ExistingEvent> CalendarEvents { get; } = [];
    public Exception? ListFails { get; set; }
    public List<(DateTimeOffset From, DateTimeOffset To)> Lists { get; } = [];

    public Task<IReadOnlyList<ExistingEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        Lists.Add((from, to));
        return ListFails is not null ? Task.FromException<IReadOnlyList<ExistingEvent>>(ListFails) : Task.FromResult<IReadOnlyList<ExistingEvent>>([.. CalendarEvents]);
    }

    public Task<CalendarWriteResult> CreateAsync(ReminderEvent evt, CancellationToken ct)
    {
        Calls.Add(evt);
        if (Fail is not null) return Task.FromException<CalendarWriteResult>(Fail);
        if (Existing?.Invoke(evt) is { } id) return Task.FromResult(new CalendarWriteResult(CalendarWriteStatus.AlreadyExists, id));
        Created.Add(evt);
        return Task.FromResult(new CalendarWriteResult(CalendarWriteStatus.Created, $"event-{Created.Count}"));
    }
}

public sealed class FakeNotifier : IAlertNotifier
{
    public Exception? Fail { get; set; }
    public List<(string Title, string Message, AlertPriority Priority)> Sent { get; } = [];
    public Task SendAsync(string title, string message, AlertPriority priority, CancellationToken ct)
    {
        if (Fail is not null) return Task.FromException(Fail);
        Sent.Add((title, message, priority));
        return Task.CompletedTask;
    }
}

public sealed class FakeSource(string accountId, params MailItem[] messages) : IMailSource
{
    public string AccountId => accountId;
    public Func<Exception?>? Fail { get; set; }
    public int Commits { get; private set; }
    public int Enumerations { get; private set; }

    public async IAsyncEnumerable<MailItem> GetNewMessagesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        Enumerations++;
        if (Fail?.Invoke() is { } ex) throw ex;
        foreach (var m in messages) { yield return m; await Task.Yield(); }
    }

    public Task CommitCheckpointAsync(CancellationToken ct) { Commits++; return Task.CompletedTask; }
}

/// <summary>The whole polling stack on fakes, with a temp heartbeat file.</summary>
public sealed class Harness : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mr-core-" + Guid.NewGuid().ToString("N"));

    public Harness(Func<ExtractionInput, ExtractionResult>? extractor = null, IEnumerable<IMailSource>? sources = null,
        params (string, string?)[] config) : this(extractor, sources, null, config) { }

    public Harness(Func<ExtractionInput, ExtractionResult>? extractor, IEnumerable<IMailSource>? sources,
        Action<IServiceCollection>? configure, params (string, string?)[] config)
    {
        Directory.CreateDirectory(_dir);
        HeartbeatPath = Path.Combine(_dir, "heartbeat");
        Clock = new MutableClock(NowUtc);
        Extractor = new FakeExtractor(extractor ?? (_ => new ExtractionResult(Next ?? [Bill()], "m", "v", "{}")));
        Sources = sources?.ToList() ?? [];

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        // Later overrides win over the default heartbeat path.
        var overrides = new[] { ("Worker:HeartbeatPath", (string?)HeartbeatPath) }.Concat(config).GroupBy(c => c.Item1).Select(g => g.Last()).ToArray();
        services.AddMailReminderCore(Config(overrides));
        services.AddSingleton<IExtractor>(Extractor);
        services.AddSingleton<IModelHost>(Host);
        services.AddSingleton<IStateStore>(Store);
        services.AddSingleton<ICalendarSink>(Sink);
        services.AddSingleton<IAlertNotifier>(Alerts);
        services.AddSingleton<IEnumerable<IMailSource>>(Sources);
        configure?.Invoke(services);
        Services = services.BuildServiceProvider();
    }

    public string HeartbeatPath { get; }
    public MutableClock Clock { get; }
    public FakeExtractor Extractor { get; }
    public FakeModelHost Host { get; } = new();
    public InMemoryStore Store { get; } = new();
    public FakeSink Sink { get; } = new();
    public FakeNotifier Alerts { get; } = new();
    public List<IMailSource> Sources { get; }
    public ServiceProvider Services { get; }
    public CycleRunner Runner => Services.GetRequiredService<CycleRunner>();
    public MailPipeline Pipeline => Services.GetRequiredService<MailPipeline>();
    /// <summary>What the default extractor returns for the next message (null means one default bill). Set it before each run.</summary>
    public IReadOnlyList<ExtractedItem>? Next { get; set; }

    public void Dispose()
    {
        Services.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public static MailItem Msg(string id, string body = BillBody, string subject = "Your bill", string from = "billing@energy.example",
        string account = "acct", bool calendar = false, bool? authenticated = true) =>
        new(account, "test", id, new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), from, "Energy Co", subject, body, [], calendar, authenticated);

    public static ExtractionResult Result(params ExtractedItem[] items) => new(items, "test-model", "v6", "{}");
}
