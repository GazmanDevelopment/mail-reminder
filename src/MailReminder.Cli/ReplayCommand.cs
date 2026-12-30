using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MailReminder.Core;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Cli;

/// <summary>
/// Runs one stored message through the whole pipeline again, for debugging. By default it is a pure preview: nothing is
/// saved and no calendar is touched. --commit saves the result, and writes an event only when Worker.DryRun is false.
/// </summary>
public static class ReplayCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        var reference = opts.MessageRef ?? throw new UsageException("replay needs --message <accountId:messageId>.");
        var colon = reference.IndexOf(':');
        if (colon <= 0 || colon == reference.Length - 1) throw new UsageException("--message must look like accountId:messageId.");
        var accountId = reference[..colon];
        var messageId = reference[(colon + 1)..];

        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var worker = sp.GetRequiredService<IOptions<WorkerOptions>>().Value;

        var source = sp.GetRequiredService<IEnumerable<IMailSource>>().OfType<IReplayableSource>()
            .FirstOrDefault(s => s.AccountId.Equals(accountId, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"No account '{accountId}' is configured that supports replay (Microsoft and Gmail API accounts do; IMAP does not).");
        var mail = await source.GetMessageAsync(messageId, ct)
            ?? throw new UsageException("That message no longer exists in the mailbox.");

        var live = opts.Commit && !worker.DryRun;
        var store = sp.GetRequiredService<SqliteStateStore>();
        var attempts = 0;
        if (opts.Commit)
        {
            await store.MigrateAsync(ct);
            attempts = (await store.GetMessageAsync(mail.AccountId, mail.MessageId, ct))?.Attempts ?? 0;
        }

        await sp.GetRequiredService<IModelHost>().EnsureModelInstalledAsync(ct);
        var commit = await sp.GetRequiredService<MailPipeline>().ProcessAsync(mail, new PipelineState(dryRun: !live), attempts, ct);

        var sender = mail.FromAddress.Contains('@') ? mail.FromAddress[(mail.FromAddress.LastIndexOf('@') + 1)..] : "(unknown)";
        Console.WriteLine($"Message:  {mail.AccountId}/{Ids.Short(mail.MessageId)}   received {mail.ReceivedAt:dd/MM/yyyy}   sender {sender} (domain only)");
        Console.WriteLine($"Mode:     {(live ? "LIVE: calendar writes are on" : opts.Commit ? "shadow (Worker.DryRun is true): saved, nothing written to a calendar" : "preview: nothing saved, no calendar touched")}");
        Console.WriteLine($"Outcome:  {commit.Message.Outcome}{(commit.Message.LastError is null ? "" : $" ({commit.Message.LastError})")}");

        var n = 0;
        foreach (var item in commit.Items)
        {
            var e = item.Extraction;
            using var doc = JsonDocument.Parse(e.RawJson);
            var r = doc.RootElement;
            string Get(string name) => r.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
            var kind = Get("kind");
            var when = kind == "bill" ? Get("due_date") : Get("start");
            Console.WriteLine($"  [{++n}] {kind} {when}   validation {e.Validation}{(e.Reasons.Count == 0 ? "" : " (" + string.Join(", ", e.Reasons) + ")")}");
            if (item.Reminder is { } rem)
                Console.WriteLine($"      reminder {rem.Status}   invite roles resolved: {(rem.Attendees.Count == 0 ? "none" : string.Join(", ", rem.Attendees))} (none are sent)   calendar event: {(rem.GraphEventId is null ? "none" : Ids.Short(rem.GraphEventId))}");
        }

        if (opts.Commit)
        {
            var saved = await store.CommitMessageAsync(commit, ct);
            Console.WriteLine($"Saved:    reminders added {saved.RemindersAdded}, already known {saved.DuplicateReminders}");
        }
        else Console.WriteLine("Not saved. Add --commit to record this result.");
        return 0;
    }
}
