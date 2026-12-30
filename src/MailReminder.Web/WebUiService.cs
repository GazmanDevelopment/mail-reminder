using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Web;

public static class ServiceCollectionExtensions
{
    /// <summary>Adds the read-only web page. It does nothing unless Web.Enabled is true. Register it after the polling service.</summary>
    public static IServiceCollection AddMailReminderWeb(this IServiceCollection services)
    {
        services.AddSingleton<MailLinks>();
        services.AddHostedService<WebUiService>();
        return services;
    }
}

/// <summary>
/// Runs the web page in its own small host inside the worker, so none of the web stack is even started when Web.Enabled is false.
/// With it on, the passphrase must exist and be long enough or the app refuses to start: a page that is meant to be locked is never opened unlocked.
/// </summary>
public sealed class WebUiService(
    IOptions<WebOptions> web,
    IOptions<WorkerOptions> worker,
    IOptions<RetentionOptions> retention,
    IOptions<InviteesOptions> invitees,
    IMessageLogReader reader,
    ISecretProvider secrets,
    IAlertNotifier alerts,
    MailLinks links,
    TimeProvider clock,
    ILoggerFactory loggers) : IHostedService
{
    private readonly ILogger _log = loggers.CreateLogger<WebUiService>();
    private WebApplication? _app;

    public async Task StartAsync(CancellationToken ct)
    {
        var o = web.Value;
        if (!o.Enabled) { _log.LogInformation("Web page is off (Web.Enabled is false)"); return; }

        var passphrase = secrets.Get(o.PassphraseSecret);
        if (passphrase is null || passphrase.Length < WebOptions.MinPassphraseLength)
            throw new InvalidOperationException(
                $"Web.Enabled is true, but the secret file '{o.PassphraseSecret}' is missing or shorter than {WebOptions.MinPassphraseLength} characters. " +
                "Create it in the secrets folder, or set Web.Enabled to false.");

        // A problem starting the page itself (the port is taken, a bad address) is logged and the page stays off. It must not stop the mail
        // worker. A missing or short passphrase is different: that one stops the app above, so the page is never opened without its lock.
        try
        {
            // Production whatever DOTNET_ENVIRONMENT says: the developer error page would show stack traces.
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], EnvironmentName = Environments.Production });
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new ForwardingLoggerProvider(loggers));
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);   // no line per request
            builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
            builder.Services.AddSingleton<IHostLifetime, NoHostLifetime>();   // the worker's own host handles shutdown signals
            builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, "");
            builder.WebHost.UseKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = WebApp.MaxBodyBytes;
                k.Limits.MaxRequestHeadersTotalSize = 8192;
                k.Limits.MaxConcurrentConnections = 50;
                k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
                k.Listen(IPAddress.Parse(o.ListenAddress), o.Port);
            });

            var tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);
            var services = new WebAppServices(
                o, new PassphraseCheck(passphrase),
                new LoginThrottle(o.MaxFailures, TimeSpan.FromMinutes(o.LockoutMinutes), clock),
                new SessionStore(TimeSpan.FromHours(o.SessionHours), clock),
                reader, links, tz, clock, _log, onLockout: SendLockoutAlertAsync, detailDays: retention.Value.GetEffectiveMessageDetailDays(),
                inviteSwitches: new InviteSwitches(invitees.Value.Work.Enabled, invitees.Value.Spouse.Enabled));

            _app = builder.Build();
            WebApp.Map(_app, services);
            await _app.StartAsync(ct);
            _log.LogInformation("Web page is on, listening on {Address}:{Port}", o.ListenAddress, o.Port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError("Web page could not start and stays off ({Type}: {Message}). Mail processing carries on.", ex.GetType().Name, ex.Message);
            await StopAsync(CancellationToken.None);
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var app = _app;
        _app = null;
        if (app is null) return;
        try { await app.StopAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Web page did not stop cleanly ({Type})", ex.GetType().Name); }
        await app.DisposeAsync();
    }

    /// <summary>Someone has been guessing. Says nothing about who or what, only that the lockout started.</summary>
    private async Task SendLockoutAlertAsync()
    {
        try
        {
            await alerts.SendAsync("Web page locked",
                $"The mail reminder web page had {web.Value.MaxFailures} wrong passphrases in a row and is locked for {web.Value.LockoutMinutes} minutes.",
                AlertPriority.Default, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Lockout alert could not be sent ({Type})", ex.GetType().Name);
        }
    }

    private sealed class ForwardingLoggerProvider(ILoggerFactory outer) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => outer.CreateLogger(categoryName);
        public void Dispose() { }
    }

    private sealed class NoHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
