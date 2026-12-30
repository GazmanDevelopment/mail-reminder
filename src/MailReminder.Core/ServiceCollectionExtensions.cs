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
        Bind<CalendarOptions>(services, config, CalendarOptions.SectionName);
        Bind<FiltersOptions>(services, config, FiltersOptions.SectionName);
        Bind<ValidationRulesOptions>(services, config, ValidationRulesOptions.SectionName);
        Bind<InviteesOptions>(services, config, InviteesOptions.SectionName);
        Bind<AlertsOptions>(services, config, AlertsOptions.SectionName);
        Bind<RetentionOptions>(services, config, RetentionOptions.SectionName);
        Bind<StorageOptions>(services, config, StorageOptions.SectionName);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IItemValidator, ItemValidator>();
        services.TryAddSingleton<IInvitePolicy, InvitePolicy>();
        services.TryAddSingleton<EventBuilder>();
        services.TryAddSingleton<MailPipeline>();
        services.TryAddSingleton<CycleRunner>();
        return services;
    }

    private static void Bind<T>(IServiceCollection services, IConfiguration config, string section) where T : class =>
        services.AddOptions<T>().Bind(config.GetSection(section)).ValidateDataAnnotations().ValidateOnStart();
}
