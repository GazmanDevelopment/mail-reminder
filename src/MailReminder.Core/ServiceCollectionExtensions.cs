using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

public static class ServiceCollectionExtensions
{
    /// <summary>Binds and validates every options section on start, and registers the Core services.</summary>
    public static IServiceCollection AddMailReminderCore(this IServiceCollection services, IConfiguration config)
    {
        Bind<WorkerOptions>(services, config, WorkerOptions.SectionName);
        Bind<OllamaOptions>(services, config, OllamaOptions.SectionName);
        Bind<AccountsOptions>(services, config, AccountsOptions.SectionName);
        services.AddOptions<CalendarOptions>().Bind(config.GetSection(CalendarOptions.SectionName)).ValidateDataAnnotations()
            .Validate<IOptions<AccountsOptions>, IOptions<WorkerOptions>>(
                // With Microsoft accounts configured the id must match one. With none, that is only acceptable in dry-run,
                // where the calendar is never called. Calendar writes need a real account.
                (c, a, w) => a.Value.Microsoft.Count == 0
                    ? w.Value.DryRun
                    : a.Value.Microsoft.Any(m => string.Equals(m.Id, c.AccountId, StringComparison.OrdinalIgnoreCase)),
                "Calendar.AccountId must be the Id of a configured Microsoft account (and calendar writes need one).")
            .ValidateOnStart();
        Bind<FiltersOptions>(services, config, FiltersOptions.SectionName);
        Bind<ValidationRulesOptions>(services, config, ValidationRulesOptions.SectionName);
        Bind<InviteesOptions>(services, config, InviteesOptions.SectionName);
        Bind<AlertsOptions>(services, config, AlertsOptions.SectionName);
        Bind<RetentionOptions>(services, config, RetentionOptions.SectionName);
        Bind<OcrOptions>(services, config, OcrOptions.SectionName);
        Bind<WebOptions>(services, config, WebOptions.SectionName);
        Bind<StorageOptions>(services, config, StorageOptions.SectionName);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IItemValidator, ItemValidator>();
        services.TryAddSingleton<IInvitePolicy, InvitePolicy>();
        services.TryAddSingleton<EventBuilder>();
        services.TryAddSingleton<MailPipeline>();
        services.TryAddSingleton<PollTracker>();
        services.TryAddSingleton<ModelBackoff>();
        services.TryAddSingleton<DailyDigest>();
        services.TryAddSingleton<CycleRunner>();
        return services;
    }

    private static void Bind<T>(IServiceCollection services, IConfiguration config, string section) where T : class =>
        services.AddOptions<T>().Bind(config.GetSection(section)).ValidateDataAnnotations().ValidateOnStart();
}
