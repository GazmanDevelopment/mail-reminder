using Microsoft.Extensions.DependencyInjection;
using MailReminder.Core;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Cli;

/// <summary>Read-only probe of the duplicate-detection query. It asks for a made-up key, so it finds nothing and changes nothing.</summary>
public static class CalendarCheckCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var sink = sp.GetRequiredService<ICalendarSink>() as GraphCalendarSink
            ?? throw new UsageException("The configured calendar sink is not the Graph sink.");

        var key = new string('0', 64);
        Console.WriteLine($"Extended property id: {GraphCalendarSink.ExtendedPropertyId}");
        Console.WriteLine($"Lookup window: +/- {GraphCalendarSink.LookupWindowDays} days around the event date");
        try
        {
            var found = await sink.FindByKeyAsync(key, DateTime.Today, ct);
            Console.WriteLine(found is null
                ? "OK: Graph accepted the duplicate-detection query and found no event for a made-up key (nothing was written)."
                : "UNEXPECTED: an event carries the all-zero test key.");
            return found is null ? 0 : 1;
        }
        catch (GraphException ex)
        {
            Console.WriteLine($"FAILED: Graph answered HTTP {(int)ex.StatusCode} {ex.StatusCode} to the lookup query.");
            return 1;
        }
    }
}
