using Microsoft.Extensions.DependencyInjection;
using MailReminder.Infrastructure;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Cli;

/// <summary>Live self-test of calendar writes. It only runs with --commit and Worker.DryRun false, because it really writes (and then deletes) one event.</summary>
public static class CalendarSelfTestCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var test = sp.GetRequiredService<MailSourceFactory>().CreateCalendarSelfTest()
            ?? throw new UsageException("No Microsoft account matches Calendar.AccountId, so there is no calendar to test.");

        if (opts.Commit && sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MailReminder.Core.WorkerOptions>>().Value.DryRun)
            throw new UsageException("Worker.DryRun is true, and nothing may write to a calendar while it is. Set Worker.DryRun to false in the settings file this command reads " +
                "(--config), then run it again. A running worker is not affected until it restarts.");

        if (!opts.Commit)
        {
            Console.WriteLine($"This would create ONE event titled \"{CalendarSelfTest.Subject}\" with no attendees, about 13 months from now,");
            Console.WriteLine("check that creating it twice makes one event, read it back, then delete it and confirm it is gone.");
            Console.WriteLine("Nothing was written. Add --commit to run it.");
            return 0;
        }

        var steps = await test.RunAsync(s => Console.WriteLine($"{(s.Ok ? "PASS" : "FAIL")}  {s.Name} ({s.Detail})"), ct);
        var ok = steps.Count > 0 && steps.All(s => s.Ok);
        Console.WriteLine(ok ? "All steps passed. The test event was deleted." : "FAILED. See the lines above.");
        return ok ? 0 : 1;
    }
}
