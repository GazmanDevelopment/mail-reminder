using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MailReminder.Core;
using MailReminder.Infrastructure;
using MailReminder.Infrastructure.Evaluation;

namespace MailReminder.Cli;

/// <summary>Builds the configuration and service container for one CLI run (optionally for one model tag).</summary>
public static class CliHost
{
    public static IConfiguration BuildConfig(string? extraConfigPath, string? modelOverride)
    {
        var b = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Local.json", optional: true);
        if (extraConfigPath is not null) b.AddJsonFile(Path.GetFullPath(extraConfigPath), optional: false);
        if (modelOverride is not null) b.AddInMemoryCollection([new("Ollama:Model", modelOverride)]);
        return b.Build();
    }

    public static ServiceProvider BuildServices(IConfiguration config)
    {
        var services = new ServiceCollection();
        var clock = new EvalClock();
        services.AddSingleton(clock);
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging();
        services.AddMailReminderCore(config);
        services.AddOllamaExtractor();
        services.AddMailReminderInfrastructure();
        services.AddTransient<EvalRunner>();
        return services.BuildServiceProvider();
    }
}
