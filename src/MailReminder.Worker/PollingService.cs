using Microsoft.Extensions.Options;
using MailReminder.Core;
using MailReminder.Infrastructure.Ollama;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Worker;

/// <summary>Runs a polling cycle immediately and then every PollInterval, for as long as the host runs.</summary>
public sealed class PollingService(
    CycleRunner runner,
    SqliteStateStore store,
    DailyDigest digest,
    IOptions<WorkerOptions> worker,
    IHostApplicationLifetime lifetime,
    ILogger<PollingService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await store.MigrateAsync(ct);

        log.LogInformation("Polling every {Interval} in {Mode}", worker.Value.PollInterval, worker.Value.DryRun ? "shadow mode (no calendar writes)" : "LIVE mode (calendar writes are ON)");
        using var timer = new PeriodicTimer(worker.Value.PollInterval);
        do
        {
            try
            {
                await runner.RunOnceAsync(ct);
                await digest.MaybeSendAsync(ct);   // after the cycle, so the day's numbers include it
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ModelNotInstalledException ex)
            {
                // A typo in the model tag stops the app with a clear message, not a silent outage.
                log.LogCritical("{Message}", ex.Message);
                Environment.ExitCode = 1;
                lifetime.StopApplication();
                return;
            }
            catch (Exception ex)
            {
                // A bug in one cycle must not end the service.
                log.LogError("Cycle failed unexpectedly ({Type}: {Message})", ex.GetType().Name, ex.Message);
            }
        }
        while (await WaitAsync(timer, ct));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
