using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Gmail;
using MailReminder.Infrastructure.Graph;
using MailReminder.Infrastructure.Imap;

namespace MailReminder.Infrastructure;

/// <summary>Builds the configured mail sources and the per-account sign-in objects (shared with the `auth` command).</summary>
public sealed class MailSourceFactory(
    IOptions<AccountsOptions> accounts,
    IOptions<StorageOptions> storage,
    IOptions<WorkerOptions> worker,
    IOptions<CalendarOptions> calendar,
    IOptions<InviteesOptions> invitees,
    IHttpClientFactory httpFactory,
    ISecretProvider secrets,
    IStateStore store,
    TimeProvider clock,
    ILoggerFactory loggers,
    Content.IPdfOcr? ocr = null)
{
    public const string GraphClientName = "graph";
    public const string GmailClientName = "gmail";
    private static readonly Uri GmailBase = new("https://gmail.googleapis.com/gmail/v1/");
    private readonly Dictionary<string, GraphClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _clientsLock = new();
    private static readonly Uri GraphBase = new("https://graph.microsoft.com/v1.0/");

    private TokenCacheFile CacheFile(string fileName)
    {
        var keys = Path.Combine(storage.Value.KeysDirectory, "dp");
        Directory.CreateDirectory(keys);
        var protector = KeyRing(keys).CreateProtector("MailReminder.TokenCache.v1");
        return new TokenCacheFile(Path.Combine(storage.Value.KeysDirectory, fileName), protector);
    }

    public MsalTokenProvider CreateTokenProvider(MicrosoftAccountOptions account) =>
        new(account.Id, account.ClientId, CacheFile($"msal-{account.Id}.bin"), loggers.CreateLogger<MsalTokenProvider>(), account.Authority);

    /// <summary>Where one Gmail account's Google token is kept, encrypted (also used by `import-token google`).</summary>
    public EncryptedTokenDataStore CreateGoogleTokenStore(GmailAccountOptions account) => new(CacheFile($"google-{account.Id}.bin"));

    public GoogleTokenProvider CreateGoogleTokenProvider(GmailAccountOptions account) =>
        new(account.Id, secrets, CacheFile($"google-{account.Id}.bin"), loggers.CreateLogger<GoogleTokenProvider>());

    public GraphClient CreateGmailClient(IAccessTokenProvider tokens)
    {
        var http = httpFactory.CreateClient(GmailClientName);
        http.BaseAddress ??= GmailBase;
        return new GraphClient(http, tokens, loggers.CreateLogger<GraphClient>(), null, "Gmail");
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
        return new GraphCalendarSink(ClientFor(account), invitees.Value, loggers.CreateLogger<GraphCalendarSink>());
    }

    /// <summary>The live self-test of calendar writes (`calendar-selftest`), on the account that holds the calendar. Null when there is none.</summary>
    public CalendarSelfTest? CreateCalendarSelfTest()
    {
        var account = accounts.Value.Microsoft.FirstOrDefault(a => a.Id.Equals(calendar.Value.AccountId, StringComparison.OrdinalIgnoreCase));
        if (account is null) return null;
        var client = ClientFor(account);
        return new CalendarSelfTest(client, new GraphCalendarSink(client, invitees.Value, loggers.CreateLogger<GraphCalendarSink>()), clock,
            reminderMinutes: calendar.Value.AppointmentReminderMinutes);
    }

    public IReadOnlyList<IMailSource> CreateSources()
    {
        var sources = new List<IMailSource>();
        foreach (var account in accounts.Value.Microsoft)
        {
            var graph = ClientFor(account);
            sources.Add(new GraphMailSource(account.Id, account.Folders, worker.Value.BackfillDays, graph, store, clock, loggers.CreateLogger<GraphMailSource>(), account.TrustedAuthservId, ocr));
        }
        foreach (var g in accounts.Value.Gmail)
        {
            if (g.Mode.Equals("Imap", StringComparison.OrdinalIgnoreCase))
                sources.Add(new ImapSource(g.Id, g.Address, g.Folders, worker.Value.BackfillDays, new MailKitImapConnector(), secrets, store, clock, loggers.CreateLogger<ImapSource>(), ocr));
            else
                sources.Add(new GmailApiSource(g.Id, g.Address, g.Labels, worker.Value.BackfillDays, CreateGmailClient(CreateGoogleTokenProvider(g)), store, clock, loggers.CreateLogger<GmailApiSource>(), ocr));
        }
        return sources;
    }
}
