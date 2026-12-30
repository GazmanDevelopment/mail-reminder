using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Display;

namespace MailReminder.Infrastructure.Logging;

/// <summary>
/// Builds the Serilog logger: one JSON object per line on the console by default (<c>Logging:Format</c> = "text" for a terminal).
/// Levels are read from the usual <c>Logging:LogLevel</c> section. The code only ever logs ids (as short hashes), counts and
/// exception type names, never subjects, bodies or addresses, and the JSON carries nothing but what the message template holds.
/// </summary>
public static class LogSetup
{
    public const string TextTemplate = "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    public static Logger Create(IConfiguration config, TextWriter? output = null)
    {
        var json = !string.Equals(config["Logging:Format"], "text", StringComparison.OrdinalIgnoreCase);
        ITextFormatter formatter = json ? new RenderedCompactJsonFormatter() : new MessageTemplateTextFormatter(TextTemplate);

        var levels = config.GetSection("Logging:LogLevel");
        var lc = new LoggerConfiguration()
            .MinimumLevel.Is(ParseLevel(levels["Default"], LogEventLevel.Information))
            .Enrich.WithProperty("App", "mail-reminder");
        foreach (var entry in levels.GetChildren().Where(c => !c.Key.Equals("Default", StringComparison.OrdinalIgnoreCase)))
            lc = lc.MinimumLevel.Override(entry.Key, ParseLevel(entry.Value, LogEventLevel.Information));

        // Console.Out flushes on every write, so `docker logs` is never behind.
        return lc.WriteTo.Sink(new TextWriterSink(output ?? Console.Out, formatter)).CreateLogger();
    }

    /// <summary>Maps the Microsoft logging level names (Trace, Debug, Information, Warning, Error, Critical) onto Serilog's.</summary>
    public static LogEventLevel ParseLevel(string? name, LogEventLevel fallback) => name?.Trim().ToLowerInvariant() switch
    {
        "trace" => LogEventLevel.Verbose,
        "debug" => LogEventLevel.Debug,
        "information" => LogEventLevel.Information,
        "warning" => LogEventLevel.Warning,
        "error" => LogEventLevel.Error,
        "critical" => LogEventLevel.Fatal,
        "none" => (LogEventLevel)int.MaxValue,   // above every level: logs nothing
        _ => fallback,
    };

    private sealed class TextWriterSink(TextWriter writer, ITextFormatter formatter) : ILogEventSink
    {
        private readonly object _lock = new();

        public void Emit(LogEvent logEvent)
        {
            lock (_lock)
            {
                formatter.Format(logEvent, writer);
                writer.Flush();
            }
        }
    }
}
