using System.Net.Http.Headers;
using System.Text.Json;
using Google.Apis.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MailReminder.Core;
using MailReminder.Infrastructure.Gmail;

namespace MailReminder.Cli;

/// <summary>`auth google`: the interactive sign-in. Run it on a machine with a browser, then import the file it writes.</summary>
public static class AuthGoogleCommand
{
    public static async Task<int> RunAsync(Options opts, CancellationToken ct)
    {
        if (opts.Account is null) throw new UsageException("auth google needs --account <id>.");
        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var account = sp.GetRequiredService<IOptions<AccountsOptions>>().Value.Gmail
            .FirstOrDefault(a => a.Id.Equals(opts.Account, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"No Gmail account with Id '{opts.Account}' in the configuration.");
        if (!account.Mode.Equals("Api", StringComparison.OrdinalIgnoreCase))
            throw new UsageException($"'{account.Id}' uses IMAP with an app password. Only Mode \"Api\" accounts sign in with Google.");

        var outPath = Path.GetFullPath(opts.OutFile ?? $"{account.Id}.token.json");
        if (TokenFilePolicy.CheckOutputPath(outPath) is { } problem) throw new UsageException(problem);   // checked first, before the browser opens

        var clientJson = opts.ClientFile is { } f ? File.ReadAllText(f) : sp.GetRequiredService<ISecretProvider>().Get(GoogleOAuth.ClientSecretFile)
            ?? throw new UsageException("Give the OAuth client file you downloaded (a Desktop app) with --client <file>.");

        Console.WriteLine($"Signing in '{account.Id}' ({account.Address}) with read-only mail access. A browser window opens: sign in as that Google account.");
        var token = await GoogleSignIn.RunAsync(GoogleOAuth.ParseClientSecrets(clientJson),
            url => Console.WriteLine($"\nIf no browser opened, open this address yourself:\n{url}\n"), ct);

        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new UsageException("Google returned no refresh token. Remove this app at myaccount.google.com/permissions and run the command again.");

        // Prove it is the right mailbox before anything is written.
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var profile = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var email = profile.RootElement.TryGetProperty("emailAddress", out var e) ? e.GetString() : null;
        if (!string.Equals(email, account.Address, StringComparison.OrdinalIgnoreCase))
            throw new UsageException($"That sign-in was for a different mailbox than '{account.Address}'. Nothing was written. Run the command again and pick the right account.");

        var path = outPath;
        if (File.Exists(path)) File.Delete(path);   // so the owner-only mode below applies even when the file existed before
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var fs = new FileStream(path, options))
        await using (var writer = new StreamWriter(fs)) await writer.WriteAsync(NewtonsoftJsonSerializer.Instance.Serialize(token));

        Console.WriteLine($"Signed in as {account.Address}. Token file written: {path}");
        Console.WriteLine("That file is PLAINTEXT and holds a refresh token. Copy it to the NAS, run `import-token google` there, and delete every copy you made.");
        return 0;
    }
}

/// <summary>`import-token google`: encrypt a token file into the keys folder and delete the plaintext.</summary>
public static class ImportTokenCommand
{
    public static Task<int> RunAsync(Options opts)
    {
        if (opts.Positional.Count != 1 || opts.Positional[0] != "google") throw new UsageException("Usage: import-token google --account <id> --file <token.json>");
        if (opts.Account is null) throw new UsageException("import-token google needs --account <id>.");
        if (opts.InputFile is null) throw new UsageException("import-token google needs --file <token.json>.");
        return RunCoreAsync(opts);
    }

    private static async Task<int> RunCoreAsync(Options opts)
    {
        var config = CliHost.BuildConfig(opts.Config, null);
        await using var sp = CliHost.BuildServices(config);
        var account = sp.GetRequiredService<IOptions<AccountsOptions>>().Value.Gmail
            .FirstOrDefault(a => a.Id.Equals(opts.Account, StringComparison.OrdinalIgnoreCase))
            ?? throw new UsageException($"No Gmail account with Id '{opts.Account}' in the configuration.");
        if (!File.Exists(opts.InputFile)) throw new UsageException("Token file not found.");

        var store = sp.GetRequiredService<MailReminder.Infrastructure.MailSourceFactory>().CreateGoogleTokenStore(account);
        try
        {
            var result = await GoogleTokenImporter.ImportAsync(opts.InputFile!, store);
            Console.WriteLine($"Imported the sign-in for '{account.Id}' (encrypted in the keys folder).");
            Console.WriteLine(result.InputDeleted ? "The plaintext token file was deleted." : result.Warning);
            return result.InputDeleted ? 0 : 1;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
