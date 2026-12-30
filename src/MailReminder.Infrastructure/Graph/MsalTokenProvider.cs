using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;

namespace MailReminder.Infrastructure.Graph;

public interface IAccessTokenProvider
{
    string AccountId { get; }
    /// <summary>A valid access token, refreshed from the cached refresh token when needed.</summary>
    /// <exception cref="ReauthenticationRequiredException">There is no usable sign-in: run `auth microsoft`.</exception>
    Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct);
}

/// <summary>MSAL public client, device code sign-in. The authority is "consumers" for a personal account, or the tenant for a work-style account.</summary>
public sealed class MsalTokenProvider : IAccessTokenProvider
{
    public const string Authority = MicrosoftAccountOptions.ConsumersAuthority;   // the default: personal Microsoft accounts

    /// <summary>Exactly these Graph scopes. offline_access (the refresh token) is added by MSAL itself. Never add scopes.</summary>
    public static readonly string[] Scopes = ["User.Read", "Mail.Read", "Calendars.ReadWrite"];

    private readonly IPublicClientApplication _app;
    private readonly ILogger _log;

    public MsalTokenProvider(string accountId, string clientId, TokenCacheFile cache, ILogger<MsalTokenProvider> log, string? authority = null)
    {
        AccountId = accountId;
        _log = log;
        _app = PublicClientApplicationBuilder.Create(clientId).WithAuthority(authority ?? Authority).Build();
        _app.UserTokenCache.SetBeforeAccess(a => a.TokenCache.DeserializeMsalV3(cache.Read() ?? [], shouldClearExistingCache: true));
        _app.UserTokenCache.SetAfterAccess(a => { if (a.HasStateChanged) cache.Write(a.TokenCache.SerializeMsalV3()); });
    }

    public string AccountId { get; }

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var account = (await _app.GetAccountsAsync()).FirstOrDefault()
            ?? throw new ReauthenticationRequiredException(AccountId, $"No cached sign-in for this account. Fix: run `auth microsoft --account {AccountId}`.");
        try
        {
            var result = await _app.AcquireTokenSilent(Scopes, account).WithForceRefresh(forceRefresh).ExecuteAsync(ct);
            return result.AccessToken;
        }
        catch (MsalUiRequiredException ex)
        {
            _log.LogWarning("Account {Account}: refresh failed ({Code})", AccountId, ex.ErrorCode);
            throw new ReauthenticationRequiredException(AccountId, $"The cached sign-in can no longer be refreshed. Fix: run `auth microsoft --account {AccountId}`.", ex);
        }
        catch (MsalServiceException ex) when (ex.ErrorCode == "invalid_grant")
        {
            throw new ReauthenticationRequiredException(AccountId, $"The refresh token was rejected (invalid_grant). Fix: run `auth microsoft --account {AccountId}`.", ex);
        }
    }

    /// <summary>Device code sign-in. <paramref name="show"/> receives the code and the URL the person must visit.</summary>
    public async Task SignInAsync(Func<DeviceCodeResult, Task> show, CancellationToken ct) =>
        await _app.AcquireTokenWithDeviceCode(Scopes, show).ExecuteAsync(ct);
}
