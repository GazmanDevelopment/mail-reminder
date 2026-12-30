using System.Net;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Alerts;
using MailReminder.Infrastructure.Graph;
using Microsoft.Data.Sqlite;

namespace MailReminder.Infrastructure.Tests;

public class TokenCacheFileTests
{
    private static IDataProtectionProvider KeyRing(string dir)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("MailReminder").PersistKeysToFileSystem(new DirectoryInfo(dir));
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    private static TokenCacheFile File(TempDir dir, string keys = "keys") =>
        new(dir.File("msal-acct.bin"), KeyRing(dir.File(keys)).CreateProtector("MailReminder.TokenCache.v1"));

    [Fact]
    public void Round_trips_and_the_file_is_not_plain_text()
    {
        using var dir = new TempDir();
        var f = File(dir);
        var secret = Encoding.UTF8.GetBytes("refresh-token-abc123-very-secret");
        f.Write(secret);

        f.Read().ShouldBe(secret);
        var onDisk = System.IO.File.ReadAllBytes(f.Path);
        Encoding.UTF8.GetString(onDisk).ShouldNotContain("refresh-token");
        onDisk.ShouldNotBe(secret);
    }

    [Fact]
    public void A_missing_file_reads_as_no_cache() => File(new TempDir()).Read().ShouldBeNull();

    [Fact]
    public void Survives_a_restart_because_the_key_ring_is_on_disk()
    {
        using var dir = new TempDir();
        File(dir).Write([1, 2, 3, 4]);
        File(dir).Read().ShouldBe([1, 2, 3, 4]);   // a brand new key ring object over the same keys folder
    }

    [Fact]
    public void A_lost_key_ring_reads_as_no_cache_which_means_sign_in_again()
    {
        using var dir = new TempDir();
        File(dir, "keys-a").Write([1, 2, 3]);
        File(dir, "keys-b").Read().ShouldBeNull();
    }

    [Fact]
    public void A_tampered_file_reads_as_no_cache()
    {
        using var dir = new TempDir();
        var f = File(dir);
        f.Write([1, 2, 3, 4, 5]);
        var bytes = System.IO.File.ReadAllBytes(f.Path);
        bytes[^1] ^= 0xFF;
        System.IO.File.WriteAllBytes(f.Path, bytes);
        f.Read().ShouldBeNull();
    }

    [Fact]
    public void Writes_atomically_leaving_no_temp_file_and_creating_the_folder()
    {
        using var dir = new TempDir();
        var f = new TokenCacheFile(dir.File("nested/deeper/msal-acct.bin"), KeyRing(dir.File("keys")).CreateProtector("x"));
        f.Write([9]);
        f.Write([8]);
        Directory.GetFiles(dir.File("nested/deeper")).Select(Path.GetFileName).ShouldBe(["msal-acct.bin"]);
        f.Read().ShouldBe([8]);
    }
}

public class MsalTokenProviderTests
{
    [Fact]
    public async Task Without_a_cached_sign_in_the_account_must_sign_in_again()
    {
        using var dir = new TempDir();
        var ring = new ServiceCollection();
        ring.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(dir.File("keys")));
        var protector = ring.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("t");
        var p = new MsalTokenProvider("acct", Guid.NewGuid().ToString(), new TokenCacheFile(dir.File("c.bin"), protector), NullLogger<MsalTokenProvider>.Instance);
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => p.GetAccessTokenAsync(false, default));
        ex.AccountId.ShouldBe("acct");
        ex.Message.ShouldContain("auth microsoft --account acct");   // the alert tells you what to run
    }

    [Fact]
    public void Requests_exactly_the_three_graph_scopes_and_the_consumers_authority()
    {
        MsalTokenProvider.Scopes.ShouldBe(["User.Read", "Mail.Read", "Calendars.ReadWrite"]);
        MsalTokenProvider.Authority.ShouldBe("https://login.microsoftonline.com/consumers");
    }
}

public class NotifierTests
{
    private static NtfyNotifier Make(FakeHandler h, string? token, string url = "https://ntfy.example/base", string topic = "mail reminder") =>
        new(new HttpClient(h), Options.Create(new AlertsOptions { NtfyUrl = url, Topic = topic }), new StubSecrets(token), NullLogger<NtfyNotifier>.Instance);

    private sealed class StubSecrets(string? token) : ISecretProvider
    {
        public string? Get(string name) => name == "ntfy-token.txt" ? token : null;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string Body { get; private set; } = "";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status);
        }
    }

    [Fact]
    public async Task Posts_the_message_to_the_topic_with_title_priority_and_token()
    {
        var h = new CapturingHandler();
        var n = new NtfyNotifier(new HttpClient(h), Options.Create(new AlertsOptions { NtfyUrl = "https://ntfy.example/base/", Topic = "mail reminder" }),
            new StubSecrets("tk_secret"), NullLogger<NtfyNotifier>.Instance);
        await n.SendAsync("Sign in again", "Run the auth command.", AlertPriority.High, default);

        h.Request!.Method.ShouldBe(HttpMethod.Post);
        h.Request.RequestUri!.AbsoluteUri.ShouldBe("https://ntfy.example/base/mail%20reminder");
        h.Body.ShouldBe("Run the auth command.");
        h.Request.Headers.GetValues("Title").Single().ShouldBe("Sign in again");
        h.Request.Headers.GetValues("Priority").Single().ShouldBe("high");
        h.Request.Headers.Authorization!.ToString().ShouldBe("Bearer tk_secret");
    }

    [Fact]
    public async Task Sends_no_authorization_header_without_a_token_and_keeps_headers_ascii()
    {
        var h = new CapturingHandler();
        var n = new NtfyNotifier(new HttpClient(h), Options.Create(new AlertsOptions { NtfyUrl = "https://ntfy.example", Topic = "t" }),
            new StubSecrets(null), NullLogger<NtfyNotifier>.Instance);
        await n.SendAsync("Réminder ✓", "x", AlertPriority.Default, default);
        h.Request!.Headers.Authorization.ShouldBeNull();
        h.Request.Headers.GetValues("Title").Single().ShouldBe("R?minder ?");
        h.Request.Headers.GetValues("Priority").Single().ShouldBe("default");
    }

    [Fact]
    public async Task A_refused_alert_is_reported_to_the_caller_so_it_is_retried_and_not_counted_as_delivered()
    {
        var h = new CapturingHandler { Status = HttpStatusCode.InternalServerError };
        var n = new NtfyNotifier(new HttpClient(h), Options.Create(new AlertsOptions { NtfyUrl = "https://ntfy.example", Topic = "t" }),
            new StubSecrets(null), NullLogger<NtfyNotifier>.Instance);
        var ex = await Should.ThrowAsync<HttpRequestException>(() => n.SendAsync("t", "m", AlertPriority.Low, default));
        ex.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task The_log_only_notifier_never_throws() =>
        await new LogOnlyNotifier(NullLogger<LogOnlyNotifier>.Instance).SendAsync("t", "m", AlertPriority.High, default);
}

public class FileSecretProviderTests
{
    [Fact]
    public void Reads_a_secret_file_and_trims_it()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("ntfy-token.txt"), "  tk_abc\r\n");
        new FileSecretProvider(dir.Path).Get("ntfy-token.txt").ShouldBe("tk_abc");
    }

    [Fact] public void A_missing_secret_is_null() => new FileSecretProvider(new TempDir().Path).Get("nope.txt").ShouldBeNull();

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("..\\outside.txt")]
    [InlineData("sub/file.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    [InlineData("  ")]
    public void Names_that_are_not_plain_file_names_are_refused(string name)
    {
        using var dir = new TempDir();
        Should.Throw<ArgumentException>(() => new FileSecretProvider(dir.Path).Get(name));
    }
}

public class WiringTests
{
    [Fact]
    public async Task The_full_container_resolves_the_worker_services_and_builds_sources_from_config()
    {
        using var dir = new TempDir();
        var json = $$"""
        {
          "Worker": { "HeartbeatPath": "{{dir.File("hb").Replace("\\", "/")}}" },
          "Storage": { "DatabasePath": "{{dir.File("db/state.db").Replace("\\", "/")}}", "KeysDirectory": "{{dir.File("keys").Replace("\\", "/")}}", "SecretsDirectory": "{{dir.File("secrets").Replace("\\", "/")}}" },
          "Ollama": { "BaseUrl": "http://ollama.example:11434", "Model": "m:latest" },
          "Accounts": {
            "Microsoft": [ { "Id": "ms-personal", "ClientId": "00000000-0000-0000-0000-000000000001", "Folders": ["Inbox"] } ],
            "Gmail": [ { "Id": "gmail-1", "Address": "me@example.com", "Mode": "Api" } ]
          },
          "Calendar": { "AccountId": "ms-personal" },
          "Invitees": { "Work": { "WorkingHours": { "Days": ["Mon"] } } }
        }
        """;
        var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMailReminderCore(config).AddOllamaExtractor().AddMailReminderInfrastructure();
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<CycleRunner>().ShouldNotBeNull();
        sp.GetRequiredService<IModelHost>().ShouldNotBeNull();
        sp.GetRequiredService<ICalendarSink>().ShouldBeOfType<GraphCalendarSink>();   // the only thing that can write a calendar
        sp.GetRequiredService<MailPipeline>().ShouldNotBeNull();
        sp.GetRequiredService<DailyDigest>().ShouldNotBeNull();                       // phase 7: the worker asks it once per cycle
        sp.GetRequiredService<MailReminder.Infrastructure.Content.IPdfOcr>().ShouldBeOfType<MailReminder.Infrastructure.Content.PdfOcr>();
        sp.GetRequiredService<PollTracker>().ShouldBeSameAs(sp.GetRequiredService<PollTracker>());
        sp.GetRequiredService<IAlertNotifier>().ShouldBeOfType<LogOnlyNotifier>();   // no ntfy configured
        var sources = sp.GetRequiredService<IEnumerable<IMailSource>>().ToList();
        sources.Select(s => s.AccountId).ShouldBe(["ms-personal", "gmail-1"]);

        // The database is created and migrated on demand.
        await sp.GetRequiredService<MailReminder.Infrastructure.Persistence.SqliteStateStore>().MigrateAsync(default);
        File.Exists(dir.File("db/state.db")).ShouldBeTrue();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void Gmail_accounts_get_the_source_that_matches_their_mode()
    {
        using var dir = new TempDir();
        var cfg = new Dictionary<string, string?>
        {
            ["Ollama:BaseUrl"] = "http://o:1", ["Ollama:Model"] = "m", ["Calendar:AccountId"] = "ms-personal",
            ["Invitees:Work:WorkingHours:Days:0"] = "Mon",
            ["Storage:KeysDirectory"] = dir.File("keys"), ["Storage:SecretsDirectory"] = dir.File("secrets"), ["Storage:DatabasePath"] = dir.File("db/s.db"),
            ["Accounts:Gmail:0:Id"] = "g-api", ["Accounts:Gmail:0:Address"] = "a@example.com", ["Accounts:Gmail:0:Mode"] = "Api",
            ["Accounts:Gmail:1:Id"] = "g-imap", ["Accounts:Gmail:1:Address"] = "b@example.com", ["Accounts:Gmail:1:Mode"] = "Imap",
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMailReminderCore(new ConfigurationBuilder().AddInMemoryCollection(cfg).Build()).AddOllamaExtractor().AddMailReminderInfrastructure();
        using var sp = services.BuildServiceProvider();

        var sources = sp.GetRequiredService<IEnumerable<IMailSource>>().ToList();
        sources.Select(s => s.GetType().Name).ShouldBe(["GmailApiSource", "ImapSource"]);
        sources.OfType<IReplayableSource>().Select(s => s.AccountId).ShouldBe(["g-api"]);   // only the API source can replay a message
    }

    [Fact]
    public void A_gmail_only_config_in_dry_run_still_builds_the_whole_worker()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ollama:BaseUrl"] = "http://o:1", ["Ollama:Model"] = "m", ["Calendar:AccountId"] = "ms-personal",
            ["Invitees:Work:WorkingHours:Days:0"] = "Mon",
            ["Accounts:Gmail:0:Id"] = "gmail-1", ["Accounts:Gmail:0:Address"] = "me@example.com", ["Accounts:Gmail:0:Mode"] = "Api",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMailReminderCore(config).AddOllamaExtractor().AddMailReminderInfrastructure();
        using var sp = services.BuildServiceProvider();

        sp.GetRequiredService<CycleRunner>().ShouldNotBeNull();                          // used to throw while building the pipeline
        sp.GetRequiredService<ICalendarSink>().ShouldBeOfType<DisabledCalendarSink>();
    }

    [Fact]
    public void An_ntfy_url_selects_the_real_notifier()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ollama:BaseUrl"] = "http://o:1", ["Ollama:Model"] = "m", ["Calendar:AccountId"] = "a",
            ["Invitees:Work:WorkingHours:Days:0"] = "Mon",
            ["Alerts:NtfyUrl"] = "https://ntfy.example", ["Alerts:Topic"] = "t",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMailReminderCore(config).AddOllamaExtractor().AddMailReminderInfrastructure();
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IAlertNotifier>().ShouldBeOfType<NtfyNotifier>();
    }
}
