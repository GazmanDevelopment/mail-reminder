namespace MailReminder.Cli;

public sealed class UsageException(string message) : Exception(message);

/// <summary>Tiny argument parser: positionals plus --flag and --name value options.</summary>
public sealed class Options
{
    public List<string> Positional { get; } = [];
    public List<string> Models { get; } = [];
    public string? Config { get; private set; }
    public string? Set { get; private set; }
    public string? Account { get; private set; }
    public bool ReportTiming { get; private set; }
    public bool Explain { get; private set; }
    public string? MessageRef { get; private set; }
    public bool Commit { get; private set; }
    public string? ClientFile { get; private set; }
    public string? OutFile { get; private set; }
    public string? InputFile { get; private set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--model": o.Models.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--config": o.Config = Value(); break;
                case "--set": o.Set = Value(); break;
                case "--account": o.Account = Value(); break;
                case "--report-timing": o.ReportTiming = true; break;
                case "--explain": o.Explain = true; break;
                case "--message": o.MessageRef = Value(); break;
                case "--commit": o.Commit = true; break;
                case "--client": o.ClientFile = Value(); break;
                case "--out": o.OutFile = Value(); break;
                case "--file": o.InputFile = Value(); break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal)) throw new UsageException($"Unknown option '{args[i]}'.");
                    o.Positional.Add(args[i]);
                    break;
            }
        }
        return o;
    }
}
