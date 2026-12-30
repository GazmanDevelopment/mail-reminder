using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MailReminder.Core;

namespace MailReminder.Cli;

/// <summary>Container healthcheck: exit 0 if the worker's heartbeat file is newer than twice the poll interval.</summary>
public static class HealthCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        var config = CliHost.BuildConfig(opts.Config, null);
        using var sp = CliHost.BuildServices(config);
        var worker = sp.GetRequiredService<IOptions<WorkerOptions>>().Value;

        var healthy = Heartbeat.IsHealthy(worker.HeartbeatPath, DateTimeOffset.UtcNow, worker.PollInterval * 2, out var reason);
        Console.WriteLine(healthy ? "healthy" : $"unhealthy: {reason}");
        return Task.FromResult(healthy ? 0 : 1);
    }
}
