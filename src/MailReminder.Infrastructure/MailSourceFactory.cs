using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure;

/// <summary>Builds the configured mail sources and the per-account sign-in objects (shared with the `auth` command).</summary>
public sealed class MailSourceFactory(
    IOptions<AccountsOptions> accounts,
    IOptions<StorageOptions> storage,
    IOptions<WorkerOptions> worker,
    IOptions<CalendarOptions> calendar,
    IHttpClientFactory httpFactory,
    IStateStore store,
    TimeProvider clock,
    ILoggerFactory loggers)
{
    public const string GraphClientName = "graph";
    private readonly Dictionary<string, GraphClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _clientsLock = new();
    private static readonly Uri GraphBase = new("https://graph.microsoft.com/v1.0/");

    public MsalTokenProvider CreateTokenProvider(MicrosoftAccountOptions account)
    {
        var keys = Path.Combine(storage.Value.KeysDirectory, "dp");
        Directory.CreateDirectory(keys);
        var protector = KeyRing(keys).CreateProtector("MailReminder.TokenCache.v1");
        var file = new TokenCacheFile(Path.Combine(storage.Value.KeysDirectory, $"msal-{account.Id}.bin"), protector);
        return new MsalTokenProvider(account.Id, account.ClientId, file, loggers.CreateLogger<MsalTokenProvider>(), account.Authority);
    }

    private static IDataProtectionProvider? _keyRing;
    private static readonly object KeyRingLock = new();

    /// <summary>One key ring per process, stored as XML in the keys folder (protected by dataset encryption and folder permissions).</summary>
    private static IDataProtectionProvider KeyRing(string directory)
    {
        lock (KeyRingLock)
        {
            if (_keyRing is not null) return _keyRing;
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDataProtection().SetApplicationName("MailReminder").PersistKeysToFileSystem(new DirectoryInfo(directory));
            return _keyRing = services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
        }
    }

    public GraphClient CreateGraphClient(IAccessTokenProvider tokens)
    {
        var http = httpFactory.CreateClient(GraphClientName);
        http.BaseAddress ??= GraphBase;
        return new GraphClient(http, tokens, loggers.CreateLogger<GraphClient>());
    }

    /// <summary>One sign-in object and one Graph client per account, shared by that account's mail source and the calendar sink, so they never race on the token file.</summary>
    private GraphClient ClientFor(MicrosoftAccountOptions account)
    {
        lock (_clientsLock)
        {
            if (!_clients.TryGetValue(account.Id, out var client))
                _clients[account.Id] = client = CreateGraphClient(CreateTokenProvider(account));
            return client;
        }
    }

    /// <summary>The sink that writes reminder events to the calendar of <c>Calendar.AccountId</c>.</summary>
    public ICalendarSink CreateCalendarSink()
    {
        var account = accounts.Value.Microsoft.FirstOrDefault(a => a.Id.Equals(calendar.Value.AccountId, StringComparison.OrdinalIgnoreCase));
        // Option validation guarantees an account when writes are on. Without one (dry-run, Gmail only), the calendar is never called.
        if (account is null) return new DisabledCalendarSink();
        return new GraphCalendarSink(ClientFor(account), loggers.CreateLogger<GraphCalendarSink>());
    }

    public IReadOnlyList<IMailSource> CreateSources()
    {
        var sources = new List<IMailSource>();
        foreach (var account in accounts.Value.Microsoft)
        {
            var graph = ClientFor(account);
            sources.Add(new GraphMailSource(account.Id, account.Folders, worker.Value.BackfillDays, graph, store, clock, loggers.CreateLogger<GraphMailSource>()));
        }
        if (accounts.Value.Gmail.Count > 0)
            loggers.CreateLogger<MailSourceFactory>().LogWarning("{Count} Gmail account(s) are configured but Gmail sources arrive in phase 5. They are ignored.", accounts.Value.Gmail.Count);
        return sources;
    }
}
