using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MailReminder.Infrastructure.Alerts;
using MailReminder.Infrastructure.Ollama;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the Ollama extractor as <see cref="IExtractor"/> and <see cref="IModelHost"/>. Call AddMailReminderCore first.</summary>
    public static IServiceCollection AddOllamaExtractor(this IServiceCollection services)
    {
        services.AddHttpClient<OllamaExtractor>((sp, client) =>
        {
            var o = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
            client.BaseAddress = new Uri(o.BaseUrl.TrimEnd('/') + "/");   // keeps any proxy path prefix
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;   // Polly enforces the per-request timeout
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddTransient<IExtractor>(sp => sp.GetRequiredService<OllamaExtractor>());
        services.AddTransient<IModelHost>(sp => sp.GetRequiredService<OllamaExtractor>());
        return services;
    }

    /// <summary>State store, secrets, alerts and the Microsoft Graph mail sources. Call AddMailReminderCore first.</summary>
    public static IServiceCollection AddMailReminderInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<SqliteStateStore>();
        services.AddSingleton<IStateStore>(sp => sp.GetRequiredService<SqliteStateStore>());
        services.AddSingleton<IMessageLogReader, SqliteMessageLogReader>();   // read-only, for the web page
        services.AddSingleton<ISecretProvider>(sp => new FileSecretProvider(sp.GetRequiredService<IOptions<StorageOptions>>().Value.SecretsDirectory));

        services.AddHttpClient(MailSourceFactory.GmailClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        // Long-lived clients: recycle pooled connections so a DNS change is picked up without a restart.
        services.AddHttpClient(MailSourceFactory.GraphClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        // OCR for scanned PDFs (a no-op when Ocr.Enabled is false).
        services.AddSingleton<Content.IProcessRunner, Content.ProcessRunner>();
        services.AddSingleton<Content.IPdfOcr, Content.PdfOcr>();
        services.AddSingleton<MailSourceFactory>();
        services.AddSingleton<IEnumerable<IMailSource>>(sp => sp.GetRequiredService<MailSourceFactory>().CreateSources());
        services.AddSingleton<ICalendarSink>(sp => sp.GetRequiredService<MailSourceFactory>().CreateCalendarSink());

        services.AddHttpClient<NtfyNotifier>();
        services.AddSingleton<IAlertNotifier>(sp =>
            string.IsNullOrWhiteSpace(sp.GetRequiredService<IOptions<AlertsOptions>>().Value.NtfyUrl)
                ? ActivatorUtilities.CreateInstance<LogOnlyNotifier>(sp)
                : sp.GetRequiredService<NtfyNotifier>());
        return services;
    }
}
