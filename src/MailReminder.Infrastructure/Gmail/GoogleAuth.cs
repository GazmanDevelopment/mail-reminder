using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Json;
using Google.Apis.Util.Store;
using Microsoft.Extensions.Logging;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure.Gmail;

public static class GoogleOAuth
{
    /// <summary>The only scope this app ever asks for or accepts. Read-only mail access.</summary>
    public const string GmailReadonlyScope = "https://www.googleapis.com/auth/gmail.readonly";
    public const string ClientSecretFile = "google-client.json";
    internal const string StoreKey = "user";

    public static ClientSecrets ParseClientSecrets(string json)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return GoogleClientSecrets.FromStream(ms).Secrets;
    }
}

/// <summary>Holds one Google token, encrypted with Data Protection in the keys folder (the same file mechanism as the Microsoft cache).</summary>
public sealed class EncryptedTokenDataStore(TokenCacheFile file) : IDataStore
{
    private readonly object _gate = new();

    private Dictionary<string, string> Load()
    {
        var bytes = file.Read();
        if (bytes is null) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(bytes) ?? []; }
        catch (JsonException) { return []; }
    }

    private void Save(Dictionary<string, string> d) => file.Write(JsonSerializer.SerializeToUtf8Bytes(d));

    public Task StoreAsync<T>(string key, T value)
    {
        lock (_gate) { var d = Load(); d[key] = NewtonsoftJsonSerializer.Instance.Serialize(value); Save(d); }
        return Task.CompletedTask;
    }

    public Task DeleteAsync<T>(string key)
    {
        lock (_gate) { var d = Load(); if (d.Remove(key)) Save(d); }
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        lock (_gate)
            return Task.FromResult(Load().TryGetValue(key, out var json) ? NewtonsoftJsonSerializer.Instance.Deserialize<T>(json) : default!);
    }

    public Task ClearAsync()
    {
        lock (_gate) Save([]);
        return Task.CompletedTask;
    }
}

/// <summary>Keeps the token in memory only. Used during the interactive sign-in, where the plaintext file is written deliberately.</summary>
public sealed class MemoryDataStore : IDataStore
{
    private readonly Dictionary<string, string> _d = [];
    public Task StoreAsync<T>(string key, T value) { _d[key] = NewtonsoftJsonSerializer.Instance.Serialize(value); return Task.CompletedTask; }
    public Task DeleteAsync<T>(string key) { _d.Remove(key); return Task.CompletedTask; }
    public Task<T> GetAsync<T>(string key) => Task.FromResult(_d.TryGetValue(key, out var j) ? NewtonsoftJsonSerializer.Instance.Deserialize<T>(j) : default!);
    public Task ClearAsync() { _d.Clear(); return Task.CompletedTask; }
}

/// <summary>Refreshes a stored Google token as needed. A revoked or expired refresh token (invalid_grant) means "sign in again".</summary>
public sealed class GoogleTokenProvider(
    string accountId, ISecretProvider secrets, TokenCacheFile tokenFile, ILogger<GoogleTokenProvider> log,
    Google.Apis.Http.IHttpClientFactory? tokenHttp = null) : IAccessTokenProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UserCredential? _credential;

    public string AccountId => accountId;

    private string Remedy => $"Fix: run `auth google --account {accountId}` on a PC with a browser, then `import-token google --account {accountId}` on the NAS (see GOOGLE-SETUP.md).";

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var credential = _credential ??= await LoadAsync(ct);
            try
            {
                if (forceRefresh && !await credential.RefreshTokenAsync(ct))
                    throw new ReauthenticationRequiredException(accountId, $"The Google sign-in could not be refreshed. {Remedy}");
                return await credential.GetAccessTokenForRequestAsync(null, ct)
                    ?? throw new ReauthenticationRequiredException(accountId, $"Google returned no access token. {Remedy}");
            }
            catch (TokenResponseException ex) when (ex.Error?.Error == "invalid_grant")
            {
                // Revoked, or a Testing-mode app past its 7 days: either way a person has to sign in again.
                log.LogWarning("Account {Account}: Google refresh failed (invalid_grant)", accountId);
                _credential = null;   // so a freshly imported token is picked up without restarting the worker
                throw new ReauthenticationRequiredException(accountId, $"The Google sign-in was rejected (invalid_grant). {Remedy}", ex);
            }
            catch (ReauthenticationRequiredException)
            {
                _credential = null;
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<UserCredential> LoadAsync(CancellationToken ct)
    {
        var clientJson = secrets.Get(GoogleOAuth.ClientSecretFile)
            ?? throw new ReauthenticationRequiredException(accountId, $"secrets/{GoogleOAuth.ClientSecretFile} is missing. {Remedy}");
        var store = new EncryptedTokenDataStore(tokenFile);
        var token = await store.GetAsync<TokenResponse>(GoogleOAuth.StoreKey);
        if (token is null || string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new ReauthenticationRequiredException(accountId, $"No Google sign-in has been imported for this account. {Remedy}");

        var init = new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = GoogleOAuth.ParseClientSecrets(clientJson),
            Scopes = [GoogleOAuth.GmailReadonlyScope],
            DataStore = store,
        };
        if (tokenHttp is not null) init.HttpClientFactory = tokenHttp;
        return new UserCredential(new GoogleAuthorizationCodeFlow(init), GoogleOAuth.StoreKey, token);
    }
}

/// <summary>Checks a plaintext token file and moves it into encrypted storage, then deletes the plaintext.</summary>
public static class GoogleTokenImporter
{
    public sealed record Result(bool InputDeleted, string? Warning);

    public static async Task<Result> ImportAsync(string inputPath, EncryptedTokenDataStore destination)
    {
        TokenResponse? token;
        try { token = NewtonsoftJsonSerializer.Instance.Deserialize<TokenResponse>(File.ReadAllText(inputPath)); }
        catch (Exception ex) when (ex is not OperationCanceledException and not IOException and not UnauthorizedAccessException)
        {
            throw new InvalidDataException("The file is not a token file written by `auth google`.");
        }
        if (token is null || string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new InvalidDataException("The token file has no refresh token. Revoke the app at myaccount.google.com/permissions and run `auth google` again.");

        // Never accept more than read-only mail, whoever made the file.
        var scopes = (token.Scope ?? "").Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (!scopes.SetEquals([GoogleOAuth.GmailReadonlyScope]))
            throw new InvalidDataException($"The token's scopes must be exactly {GoogleOAuth.GmailReadonlyScope}; this file has {(scopes.Count == 0 ? "none" : string.Join(", ", scopes))}.");

        await destination.StoreAsync(GoogleOAuth.StoreKey, token);

        string? warning = null;
        try { File.Delete(inputPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warning = "Imported, but the plaintext file could not be deleted. Delete it yourself now: it holds a refresh token."; }
        var deleted = !File.Exists(inputPath);
        if (!deleted && warning is null) warning = "Imported, but the plaintext file is still there. Delete it yourself now: it holds a refresh token.";
        return new Result(deleted, warning);
    }
}

/// <summary>Keeps the plaintext token file out of anything that could be committed.</summary>
public static class TokenFilePolicy
{
    /// <summary>Null if the path is acceptable; otherwise what is wrong. Inside a git work tree only a git-ignored name (*.token.json) is allowed.</summary>
    public static string? CheckOutputPath(string path)
    {
        var full = Path.GetFullPath(path);
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(full) ?? "."); dir is not null; dir = dir.Parent)
        {
            if (!Directory.Exists(Path.Combine(dir.FullName, ".git")) && !File.Exists(Path.Combine(dir.FullName, ".git"))) continue;
            return full.EndsWith(".token.json", StringComparison.OrdinalIgnoreCase)
                ? null
                : "That path is inside a git repository and its name is not git-ignored. Name the file something ending in .token.json, or write it outside the repository.";
        }
        return null;
    }
}

/// <summary>The interactive sign-in. Opens a browser through a loopback address on this machine and returns the token.</summary>
public static class GoogleSignIn
{
    public static async Task<TokenResponse> RunAsync(ClientSecrets secrets, Action<string> showUrl, CancellationToken ct)
    {
        var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = secrets,
            Scopes = [GoogleOAuth.GmailReadonlyScope],
            DataStore = new MemoryDataStore(),
            Prompt = "consent",   // forces a refresh token even if this app was approved before
        });
        var credential = await new AuthorizationCodeInstalledApp(flow, new AnnouncingReceiver(new LocalServerCodeReceiver(), showUrl))
            .AuthorizeAsync(GoogleOAuth.StoreKey, ct);
        return credential.Token;
    }

    private sealed class AnnouncingReceiver(ICodeReceiver inner, Action<string> show) : ICodeReceiver
    {
        public string RedirectUri => inner.RedirectUri;

        public Task<AuthorizationCodeResponseUrl> ReceiveCodeAsync(AuthorizationCodeRequestUrl url, CancellationToken ct)
        {
            show(url.Build().AbsoluteUri);   // in case no browser opens by itself
            return inner.ReceiveCodeAsync(url, ct);
        }
    }
}
