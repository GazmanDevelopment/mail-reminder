using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text.Json;
using MailReminder.Core;
using MailReminder.Infrastructure;

namespace MailReminder.Cli;

/// <summary>`auth microsoft --account &lt;id&gt;`: device code sign-in. The token cache is written encrypted to the keys folder.</summary>
public static class AuthCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        if (opts.Positional.Count == 1 && opts.Positional[0] == "google") return await AuthGoogleCommand.RunAsync(opts, ct);
        if (opts.Positional.Count != 1 || opts.Positional[0] != "microsoft") throw new UsageException("Usage: auth microsoft --account <id>   or   auth google --account <id>");
        if (opts.Account is null) throw new UsageException("auth microsoft needs --account <id>.");

        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var account = sp.GetRequiredService<IOptions<AccountsOptions>>().Value.Microsoft
            .FirstOrDefault(a => a.Id.Equals(opts.Account, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"No Microsoft account with Id '{opts.Account}' in the configuration.");

        var factory = sp.GetRequiredService<MailSourceFactory>();
        var tokens = factory.CreateTokenProvider(account);

        Console.WriteLine($"Signing in account '{account.Id}' ({(string.IsNullOrWhiteSpace(account.TenantId) ? "personal Microsoft account" : "tenant account")}). Sign in with the account whose mail and calendar should be used.");
        await tokens.SignInAsync(code =>
        {
            Console.WriteLine();
            Console.WriteLine(code.Message);
            Console.WriteLine();
            return Task.CompletedTask;
        }, ct);

        // Prove the token works for mail before saying so.
        var graph = factory.CreateGraphClient(tokens);
        using var inbox = await graph.GetAsync("me/mailFolders/inbox?$select=totalItemCount", ct);
        var count = inbox.RootElement.TryGetProperty("totalItemCount", out var n) ? n.GetInt32() : -1;
        Console.WriteLine($"Signed in. The inbox has {count} messages. The sign-in is cached, encrypted, for account '{account.Id}'.");
        Console.WriteLine("You will be asked to approve these permissions once: read your mail and read/write your calendar. Nothing else is requested.");
        return 0;
    }
}
