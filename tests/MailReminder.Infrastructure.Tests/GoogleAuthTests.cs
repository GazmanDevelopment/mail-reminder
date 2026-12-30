using System.Net;
using System.Text;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Http;
using Google.Apis.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MailReminder.Infrastructure.Gmail;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure.Tests;

public class GoogleTokenStoreTests
{
    internal static TokenCacheFile NewFile(TempDir dir, string keys = "keys")
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("MailReminder").PersistKeysToFileSystem(new DirectoryInfo(dir.File(keys)));
        var protector = services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("MailReminder.TokenCache.v1");
        return new TokenCacheFile(dir.File("google-gmail-1.bin"), protector);
    }

    internal static TokenResponse Token(string scope = GoogleOAuth.GmailReadonlyScope, string? refresh = "REFRESH-SECRET-1", string access = "ACCESS-1") =>
        new() { AccessToken = access, RefreshToken = refresh, Scope = scope, TokenType = "Bearer", ExpiresInSeconds = 3600, IssuedUtc = DateTime.UtcNow };

    [Fact]
    public async Task A_token_round_trips_and_is_not_readable_on_disk()
    {
        using var dir = new TempDir();
        var file = NewFile(dir);
        var store = new EncryptedTokenDataStore(file);
        await store.StoreAsync("user", Token());

        var back = await store.GetAsync<TokenResponse>("user");
        (back.RefreshToken, back.AccessToken, back.Scope).ShouldBe(("REFRESH-SECRET-1", "ACCESS-1", GoogleOAuth.GmailReadonlyScope));
        var onDisk = Encoding.UTF8.GetString(File.ReadAllBytes(file.Path));
        onDisk.ShouldNotContain("REFRESH-SECRET");
        onDisk.ShouldNotContain("refresh_token");
    }

    [Fact]
    public async Task A_missing_token_reads_as_null()
    {
        using var dir = new TempDir();
        (await new EncryptedTokenDataStore(NewFile(dir)).GetAsync<TokenResponse>("user")).ShouldBeNull();
    }

    [Fact]
    public async Task A_lost_key_ring_reads_as_no_token_so_the_account_must_sign_in_again()
    {
        using var dir = new TempDir();
        await new EncryptedTokenDataStore(NewFile(dir, "keys-a")).StoreAsync("user", Token());
        (await new EncryptedTokenDataStore(NewFile(dir, "keys-b")).GetAsync<TokenResponse>("user")).ShouldBeNull();
    }

    [Fact]
    public async Task Delete_and_clear_remove_the_token()
    {
        using var dir = new TempDir();
        var store = new EncryptedTokenDataStore(NewFile(dir));
        await store.StoreAsync("user", Token());
        await store.DeleteAsync<TokenResponse>("user");
        (await store.GetAsync<TokenResponse>("user")).ShouldBeNull();
        await store.StoreAsync("user", Token());
        await store.ClearAsync();
        (await store.GetAsync<TokenResponse>("user")).ShouldBeNull();
    }
}

public class GoogleTokenImporterTests
{
    private static string WriteToken(TempDir dir, TokenResponse t, string name = "gmail-1.token.json")
    {
        var path = dir.File(name);
        File.WriteAllText(path, NewtonsoftJsonSerializer.Instance.Serialize(t));
        return path;
    }

    [Fact]
    public async Task A_good_token_file_is_encrypted_into_the_store_and_the_plaintext_deleted()
    {
        using var dir = new TempDir();
        var store = new EncryptedTokenDataStore(GoogleTokenStoreTests.NewFile(dir));
        var input = WriteToken(dir, GoogleTokenStoreTests.Token());

        var result = await GoogleTokenImporter.ImportAsync(input, store);

        (result.InputDeleted, result.Warning).ShouldBe((true, null));
        File.Exists(input).ShouldBeFalse();
        (await store.GetAsync<TokenResponse>("user")).RefreshToken.ShouldBe("REFRESH-SECRET-1");
    }

    [Theory]
    [InlineData("https://www.googleapis.com/auth/gmail.modify")]
    [InlineData("https://mail.google.com/")]
    [InlineData("https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/gmail.send")]
    [InlineData("https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/calendar")]
    [InlineData("")]
    public async Task A_token_with_any_scope_other_than_exactly_read_only_is_refused_and_left_alone(string scope)
    {
        using var dir = new TempDir();
        var store = new EncryptedTokenDataStore(GoogleTokenStoreTests.NewFile(dir));
        var input = WriteToken(dir, GoogleTokenStoreTests.Token(scope: scope));

        var ex = await Should.ThrowAsync<InvalidDataException>(() => GoogleTokenImporter.ImportAsync(input, store));
        ex.Message.ShouldContain("exactly");
        ex.Message.ShouldNotContain("REFRESH-SECRET");
        File.Exists(input).ShouldBeTrue();                                            // nothing was deleted
        (await store.GetAsync<TokenResponse>("user")).ShouldBeNull();                 // and nothing was stored
    }

    [Fact]
    public async Task A_token_with_no_refresh_token_is_refused_with_the_way_to_fix_it()
    {
        using var dir = new TempDir();
        var input = WriteToken(dir, GoogleTokenStoreTests.Token(refresh: null));
        var ex = await Should.ThrowAsync<InvalidDataException>(() => GoogleTokenImporter.ImportAsync(input, new EncryptedTokenDataStore(GoogleTokenStoreTests.NewFile(dir))));
        ex.Message.ShouldContain("myaccount.google.com/permissions");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("[1,2,3]")]
    public async Task A_file_that_is_not_a_token_is_refused(string content)
    {
        using var dir = new TempDir();
        var input = dir.File("x.json");
        File.WriteAllText(input, content);
        await Should.ThrowAsync<InvalidDataException>(() => GoogleTokenImporter.ImportAsync(input, new EncryptedTokenDataStore(GoogleTokenStoreTests.NewFile(dir))));
        File.Exists(input).ShouldBeTrue();
    }

    [Fact]
    public async Task When_the_plaintext_cannot_be_deleted_the_import_still_succeeds_but_says_so_loudly()
    {
        using var dir = new TempDir();
        var store = new EncryptedTokenDataStore(GoogleTokenStoreTests.NewFile(dir));
        var input = WriteToken(dir, GoogleTokenStoreTests.Token());
        File.SetAttributes(input, FileAttributes.ReadOnly);   // makes File.Delete fail on Windows; on Linux the delete may succeed
        try
        {
            var result = await GoogleTokenImporter.ImportAsync(input, store);
            (await store.GetAsync<TokenResponse>("user")).RefreshToken.ShouldBe("REFRESH-SECRET-1");
            if (!result.InputDeleted) result.Warning!.ShouldContain("Delete it yourself");
        }
        finally { if (File.Exists(input)) File.SetAttributes(input, FileAttributes.Normal); }
    }
}

public class TokenFilePolicyTests
{
    [Fact]
    public void A_path_outside_any_repository_is_fine()
    {
        using var dir = new TempDir();
        TokenFilePolicy.CheckOutputPath(dir.File("anything.json")).ShouldBeNull();
    }

    [Fact]
    public void Inside_a_repository_only_a_git_ignored_name_is_allowed()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File(".git"));
        Directory.CreateDirectory(dir.File("sub"));
        TokenFilePolicy.CheckOutputPath(dir.File("gmail-1.token.json")).ShouldBeNull();
        TokenFilePolicy.CheckOutputPath(dir.File("sub/gmail-1.TOKEN.JSON")).ShouldBeNull();
        TokenFilePolicy.CheckOutputPath(dir.File("token.json"))!.ShouldContain("inside a git repository");
        TokenFilePolicy.CheckOutputPath(dir.File("sub/token.txt"))!.ShouldContain("outside the repository");
    }

    [Fact]
    public void A_git_worktree_marker_file_counts_too()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File(".git"), "gitdir: /elsewhere");
        TokenFilePolicy.CheckOutputPath(dir.File("t.json")).ShouldNotBeNull();
    }
}

public class GoogleTokenProviderTests
{
    private const string ClientJson = """
        {"installed":{"client_id":"test.apps.googleusercontent.com","client_secret":"test-secret","auth_uri":"https://accounts.google.com/o/oauth2/auth","token_uri":"https://oauth2.googleapis.com/token","redirect_uris":["http://localhost"]}}
        """;

    private sealed class FakeSecrets(string? client) : ISecretProvider
    {
        public string? Get(string name) => name == GoogleOAuth.ClientSecretFile ? client : null;
    }

    private sealed class FakeTokenServer(HttpMessageHandler handler) : Google.Apis.Http.IHttpClientFactory
    {
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) => new(new ConfigurableMessageHandler(handler));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static async Task<(GoogleTokenProvider Provider, RouterHandler Server, EncryptedTokenDataStore Store)> Make(
        TempDir dir, TokenResponse? token, string? client = ClientJson, RouterHandler? server = null)
    {
        var file = GoogleTokenStoreTests.NewFile(dir);
        var store = new EncryptedTokenDataStore(file);
        if (token is not null) await store.StoreAsync("user", token);
        server ??= new RouterHandler().Route("", _ => Json("{\"access_token\":\"NEW-ACCESS\",\"expires_in\":3600,\"token_type\":\"Bearer\"}"));
        return (new GoogleTokenProvider("gmail-1", new FakeSecrets(client), file, NullLogger<GoogleTokenProvider>.Instance, new FakeTokenServer(server)), server, store);
    }

    private static TokenResponse Expired() => new()
    {
        AccessToken = "OLD-ACCESS", RefreshToken = "REFRESH-1", Scope = GoogleOAuth.GmailReadonlyScope, TokenType = "Bearer",
        ExpiresInSeconds = 3600, IssuedUtc = DateTime.UtcNow.AddHours(-5),
    };

    [Fact]
    public async Task A_token_that_is_still_valid_is_used_without_calling_google()
    {
        using var dir = new TempDir();
        var (provider, server, _) = await Make(dir, GoogleTokenStoreTests.Token(access: "STILL-GOOD"));
        (await provider.GetAccessTokenAsync(false, default)).ShouldBe("STILL-GOOD");
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_expired_token_is_refreshed_and_the_new_one_is_saved_encrypted()
    {
        using var dir = new TempDir();
        var (provider, server, store) = await Make(dir, Expired());

        (await provider.GetAccessTokenAsync(false, default)).ShouldBe("NEW-ACCESS");
        server.Requests.Count.ShouldBe(1);
        server.Bodies.Single().ShouldNotBeNull().ShouldContain("grant_type=refresh_token");
        var saved = await store.GetAsync<TokenResponse>("user");
        (saved.AccessToken, saved.RefreshToken).ShouldBe(("NEW-ACCESS", "REFRESH-1"));   // the refresh token is kept
    }

    [Fact]
    public async Task A_forced_refresh_asks_google_even_when_the_token_looks_fine()
    {
        using var dir = new TempDir();
        var (provider, server, _) = await Make(dir, GoogleTokenStoreTests.Token(access: "LOOKS-FINE"));
        (await provider.GetAccessTokenAsync(true, default)).ShouldBe("NEW-ACCESS");
        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_revoked_or_expired_refresh_token_means_sign_in_again()
    {
        using var dir = new TempDir();
        var rejecting = new RouterHandler().Route("", _ => Json("{\"error\":\"invalid_grant\",\"error_description\":\"Token has been expired or revoked.\"}", HttpStatusCode.BadRequest));
        var (provider, _, _) = await Make(dir, Expired(), server: rejecting);
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => provider.GetAccessTokenAsync(false, default));
        ex.AccountId.ShouldBe("gmail-1");
        ex.Message.ShouldContain("invalid_grant");
    }

    [Fact]
    public async Task A_token_imported_after_a_failure_is_picked_up_without_restarting_the_worker()
    {
        using var dir = new TempDir();
        var rejecting = new RouterHandler().Route("", _ => Json("{\"error\":\"invalid_grant\"}", HttpStatusCode.BadRequest));
        var (provider, _, store) = await Make(dir, Expired(), server: rejecting);
        await Should.ThrowAsync<ReauthenticationRequiredException>(() => provider.GetAccessTokenAsync(false, default));

        // the person runs auth google and import-token google: a fresh, valid token lands in the store
        await store.StoreAsync("user", GoogleTokenStoreTests.Token(access: "FRESHLY-IMPORTED"));
        (await provider.GetAccessTokenAsync(false, default)).ShouldBe("FRESHLY-IMPORTED");
    }

    [Fact]
    public async Task The_sign_in_again_messages_say_exactly_what_to_run()
    {
        using var dir = new TempDir();
        var (provider, _, _) = await Make(dir, token: null);
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => provider.GetAccessTokenAsync(false, default));
        ex.Message.ShouldContain("auth google --account gmail-1");
        ex.Message.ShouldContain("import-token google --account gmail-1");
    }

    [Fact]
    public async Task No_imported_token_means_sign_in_again_with_the_steps()
    {
        using var dir = new TempDir();
        var (provider, _, _) = await Make(dir, token: null);
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => provider.GetAccessTokenAsync(false, default));
        ex.Message.ShouldContain("import-token");
    }

    [Fact]
    public async Task A_missing_client_file_means_sign_in_again()
    {
        using var dir = new TempDir();
        var (provider, _, _) = await Make(dir, GoogleTokenStoreTests.Token(), client: null);
        var ex = await Should.ThrowAsync<ReauthenticationRequiredException>(() => provider.GetAccessTokenAsync(false, default));
        ex.Message.ShouldContain("google-client.json");
    }

    [Fact]
    public void Only_the_read_only_scope_exists_in_this_codebase()
    {
        GoogleOAuth.GmailReadonlyScope.ShouldBe("https://www.googleapis.com/auth/gmail.readonly");
    }
}
