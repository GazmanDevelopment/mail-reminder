using MailReminder.Cli;

return await Cli.RunAsync(args);

internal static class Cli
{
    private const string Usage = """
        MailReminder CLI

        Commands:
          test-extract <file.eml|file.msg> [--model <tag>] [--config <file>] [--explain]
              Run one email through extraction and validation. Prints the model's items, the validation
              outcome and reasons, resolved invite roles, and at most 200 characters around the date text.
              --explain adds diagnostics that do not print the email body: text sizes, the pre-filter verdict and
              rule, the first date found, and the model's reply when it returned nothing. Use it to see why nothing was extracted.

          eval <corpusDir> [--model <tag>[,<tag>...]] [--set <name>] [--report-timing] [--config <file>]
              Run every set (folder with an expected.yaml) under corpusDir and print precision, recall,
              date exact-match, spouse false positives and per-file diffs. Repeat --model (or comma-separate)
              to compare several models in one run.

          auth microsoft --account <id> [--config <file>]
              Sign a personal Microsoft account in with a device code. The token is cached, encrypted.

          auth google --account <id> [--client <client.json>] [--out <file>] [--config <file>]
              Sign a Gmail account in with the read-only scope, on a machine with a browser. Checks the sign-in belongs
              to the configured address, then writes a PLAINTEXT token file (default ./<id>.token.json). Move it to the NAS
              and run import-token, which encrypts it and deletes the file.

          import-token google --account <id> --file <token.json> [--config <file>]
              Encrypt a token file made by `auth google` into the keys folder and delete the plaintext file. Refuses any
              token whose scope is not exactly gmail.readonly.

          health [--config <file>]
              Exit 0 if the worker's heartbeat file is recent (used by the container healthcheck).

          replay --message <accountId:messageId> [--commit] [--config <file>]
              Fetch one message again and run it through the full pipeline. Prints the outcome, the dates, the
              validation result and what would be recorded. Without --commit nothing is saved and no calendar is
              touched. With --commit the result is saved, and an event is written only if Worker.DryRun is false.
              The message id is the one stored in the database (accountId:messageId).

          calendar-check [--config <file>]
              Read-only. Asks Graph the duplicate-detection question for a made-up key, to prove the query works.
              Writes nothing.

          calendar-selftest [--commit] [--config <file>]
              Live check of calendar writes. With --commit (and only when Worker.DryRun is false in the settings it reads) it creates
              ONE event with no attendees about 13 months ahead, checks that creating it twice makes one event, reads it back, deletes
              it and confirms it is gone. Without --commit it only says what it would do.

          check-corpus <corpusDir>
              Load every .eml/.msg and check every expected.yaml. No model call; prints counts only.

        Settings come from appsettings.json, then appsettings.Local.json (gitignored), then --config.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            var opts = Options.Parse(args.Skip(1).ToArray());
            return args[0] switch
            {
                "test-extract" => await TestExtractCommand.RunAsync(opts, cts.Token),
                "eval" => await EvalCommand.RunAsync(opts, cts.Token),
                "check-corpus" => await CheckCorpusCommand.RunAsync(opts),
                "auth" => await AuthCommand.RunAsync(opts, cts.Token),
                "import-token" => await ImportTokenCommand.RunAsync(opts),
                "health" => await HealthCommand.RunAsync(opts),
                "replay" => await ReplayCommand.RunAsync(opts, cts.Token),
                "calendar-check" => await CalendarCheckCommand.RunAsync(opts, cts.Token),
                "calendar-selftest" => await CalendarSelfTestCommand.RunAsync(opts, cts.Token),
                _ => Fail($"Unknown command '{args[0]}'.\n\n{Usage}"),
            };
        }
        catch (UsageException ex)
        {
            return Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception ex) when (ex is MailReminder.Infrastructure.Ollama.OllamaUnavailableException
                                       or MailReminder.Core.ModelNotInstalledException
                                       or MailReminder.Infrastructure.Evaluation.ExpectedFormatException
                                       or Microsoft.Extensions.Options.OptionsValidationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            // Anything else (a model that failed to return valid JSON twice, a corrupt mail file): a clean
            // message and exit code, never a stack trace. Messages from these libraries do not carry email text.
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
