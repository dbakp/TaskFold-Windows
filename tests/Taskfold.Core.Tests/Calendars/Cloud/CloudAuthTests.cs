using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;
using static Taskfold.Core.Tests.Calendars.Cloud.Fixtures;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>Client ids from configuration, PKCE, the authorization URL, the loopback redirect, token handling and where secrets are kept. No network.</summary>
public class CloudAuthTests
{
    // ---- Configuration: client ids are never in source ----

    [Fact]
    public void NoClientIdMeansNotConfigured()
    {
        Assert.Null(CloudClientConfig.Resolve(CloudProvider.Google, _ => null, null));
        Assert.Null(CloudClientConfig.Resolve(CloudProvider.Microsoft, _ => "  ", "{}"));
        Assert.Null(CloudClientConfig.Resolve(CloudProvider.Google, _ => null, "not json"));
    }

    [Fact]
    public void ClientIdsComeFromTheEnvironmentOrTheFileAndTheEnvironmentWins()
    {
        var file = """{"google":{"clientId":"file-google-id.invalid","clientSecret":"file-secret"},"microsoft":{"clientId":"file-ms-client-id","tenant":"organizations"}}""";
        var g = CloudClientConfig.Resolve(CloudProvider.Google, _ => null, file)!;
        Assert.Equal("file-google-id.invalid", g.ClientId); Assert.Equal("file-secret", g.ClientSecret);
        var m = CloudClientConfig.Resolve(CloudProvider.Microsoft, _ => null, file)!;
        Assert.Equal("organizations", m.Tenant);
        var env = new Dictionary<string, string> { [CloudClientConfig.GoogleIdVar] = "env-google-id.invalid", [CloudClientConfig.MicrosoftIdVar] = "env-ms-client-id" };
        Assert.Equal("env-google-id.invalid", CloudClientConfig.Resolve(CloudProvider.Google, k => env.GetValueOrDefault(k), file)!.ClientId);
        var mEnv = CloudClientConfig.Resolve(CloudProvider.Microsoft, k => env.GetValueOrDefault(k), null)!;
        Assert.Equal("env-ms-client-id", mEnv.ClientId); Assert.Equal("common", mEnv.Tenant);
    }

    [Fact]
    public void ABadTenantFallsBackToCommonAndSecretsStayOffMicrosoft()
    {
        var env = new Dictionary<string, string> { [CloudClientConfig.MicrosoftIdVar] = "env-ms-client-id", [CloudClientConfig.MicrosoftTenantVar] = "../evil" };
        Assert.Equal("common", CloudClientConfig.Resolve(CloudProvider.Microsoft, k => env.GetValueOrDefault(k), null)!.Tenant);
        Assert.Null(CloudClientConfig.Resolve(CloudProvider.Microsoft, k => env.GetValueOrDefault(k), null)!.ClientSecret);
    }

    [Fact]
    public void FileOnDiskIsReadFromTheDataFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "taskfold-oauth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, CloudClientConfig.FileName), """{"microsoft":{"clientId":"disk-client-id"}}""");
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CloudClientConfig.MicrosoftIdVar)))
                Assert.Equal("disk-client-id", CloudClientConfig.Resolve(CloudProvider.Microsoft, dir)?.ClientId);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- PKCE and the authorization URL ----

    [Fact]
    public void PkceChallengeMatchesTheRfcExample()
        => Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.ChallengeFor("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));

    [Fact]
    public void PkceVerifiersAreLongUrlSafeAndFresh()
    {
        var a = Pkce.Create(); var b = Pkce.Create();
        Assert.Equal(64, a.Verifier.Length);
        Assert.All(a.Verifier, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.NotEqual(a.Verifier, b.Verifier);
        Assert.Equal(Pkce.ChallengeFor(a.Verifier), a.Challenge);
    }

    [Theory]
    [InlineData(CloudProvider.Google, "https://accounts.google.com/o/oauth2/v2/auth", "access_type=offline")]
    [InlineData(CloudProvider.Microsoft, "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", "response_mode=query")]
    public void AuthorizationUrlUsesCodeFlowWithPkceAndTheLoopbackRedirect(CloudProvider p, string endpoint, string extra)
    {
        var pkce = Pkce.Create();
        var url = OAuthClient.AuthorizationUrl(p, Client(p), p.ReadScopes(), "http://127.0.0.1:5000/", "st8", pkce);
        Assert.StartsWith(endpoint + "?", url);
        Assert.Contains("response_type=code", url); Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("code_challenge=" + pkce.Challenge, url); Assert.Contains("state=st8", url);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1:5000/"), url);
        Assert.Contains(extra, url);
        Assert.DoesNotContain(pkce.Verifier, url);
        Assert.DoesNotContain("client_secret", url);
    }

    [Fact]
    public void ReadScopesAreReadOnlyAndWriteScopesAreSeparate()
    {
        Assert.Equal(["https://www.googleapis.com/auth/calendar.readonly"], CloudProvider.Google.ReadScopes());
        Assert.Equal(["offline_access", "Calendars.Read"], CloudProvider.Microsoft.ReadScopes());
        Assert.False(CloudProvider.Google.HasWrite(string.Join(' ', CloudProvider.Google.ReadScopes())));
        Assert.True(CloudProvider.Google.HasWrite(string.Join(' ', CloudProvider.Google.WriteScopes())));
        Assert.False(CloudProvider.Microsoft.HasWrite("offline_access Calendars.Read"));
        Assert.True(CloudProvider.Microsoft.HasWrite("openid Calendars.ReadWrite"));
        Assert.DoesNotContain(CloudProvider.Microsoft.ReadScopes(), s => s.Contains("ReadWrite"));
    }

    // ---- Loopback redirect ----

    [Fact]
    public void LoopbackParsesTheRedirectAndRejectsAnythingElse()
    {
        const string host = "127.0.0.1:5000";
        var ok = TcpLoopbackFactory.Parse($"GET /?code=a%2Fb&state=xyz HTTP/1.1\r\nHost: {host}\r\n\r\n", host)!;
        Assert.Equal("a/b", ok["code"]); Assert.Equal("xyz", ok["state"]);
        Assert.NotNull(TcpLoopbackFactory.Parse($"GET /?error=access_denied&state=x HTTP/1.1\r\nHost: {host}\r\n\r\n", host));
        Assert.Null(TcpLoopbackFactory.Parse($"GET /favicon.ico HTTP/1.1\r\nHost: {host}\r\n\r\n", host));
        Assert.Null(TcpLoopbackFactory.Parse($"GET /other?code=1 HTTP/1.1\r\nHost: {host}\r\n\r\n", host));
        Assert.Null(TcpLoopbackFactory.Parse($"POST /?code=1 HTTP/1.1\r\nHost: {host}\r\n\r\n", host));
        Assert.Null(TcpLoopbackFactory.Parse("GET /?code=1 HTTP/1.1\r\nHost: evil.example\r\n\r\n", host)); // DNS rebinding
    }

    [Fact]
    public async Task TheRealLoopbackListensOnLoopbackAndAnswersTheBrowser()
    {
        using var receiver = new TcpLoopbackFactory().Start();
        Assert.StartsWith("http://127.0.0.1:", receiver.RedirectUri);
        var wait = receiver.WaitForCallbackAsync(CancellationToken.None);
        using var client = new HttpClient();
        var page = await client.GetStringAsync(receiver.RedirectUri + "?code=abc&state=s1");
        var query = await wait;
        Assert.Equal("abc", query["code"]); Assert.Equal("s1", query["state"]);
        Assert.Contains("close this tab", page);
    }

    // ---- Tokens ----

    [Fact]
    public void TokenResponsesAreReadAndErrorsBecomeSentencesWithoutBodies()
    {
        var ok = OAuthClient.Parse(FakeHttp.Json(TokenJson("A", "R", "s1 s2", 100)), Now);
        Assert.Equal(("A", "R", "s1 s2"), (ok.AccessToken, ok.RefreshToken, ok.Scope)); Assert.Equal(Now.AddSeconds(100), ok.ExpiresAt);
        Assert.Equal(CloudFailure.SignIn, Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("""{"error":"invalid_grant","error_description":"secret-detail"}""", 400), Now)).Kind);
        var denied = Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("""{"error":"access_denied"}""", 400), Now));
        Assert.Equal(CloudFailure.Cancelled, denied.Kind);
        var bad = Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("""{"error":"invalid_client","error_description":"secret-detail"}""", 401), Now));
        Assert.Equal(CloudFailure.NotConfigured, bad.Kind); Assert.DoesNotContain("secret-detail", bad.Message);
        Assert.Equal(CloudFailure.Throttled, Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("{}", 429), Now)).Kind);
        Assert.Equal(CloudFailure.Unavailable, Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("oops", 503), Now)).Kind);
        Assert.Equal(CloudFailure.InvalidResponse, Assert.Throws<CloudCalendarException>(() => OAuthClient.Parse(FakeHttp.Json("""{"access_token":"x\ny"}"""), Now)).Kind);
    }

    [Fact]
    public async Task ExchangeSendsTheCodeAndTheVerifierAndGoogleSendsItsInstalledAppSecret()
    {
        var http = new FakeHttp { Handler = _ => FakeHttp.Json(TokenJson("A", "R")) };
        await new OAuthClient(http).ExchangeAsync(CloudProvider.Google, Client(CloudProvider.Google), "c0de", "http://127.0.0.1:1/", "ver1fier", Now, default);
        var body = http.Requests.Single().Body!;
        Assert.Equal("https://oauth2.googleapis.com/token", http.Requests.Single().Url);
        Assert.Contains("grant_type=authorization_code", body); Assert.Contains("code=c0de", body); Assert.Contains("code_verifier=ver1fier", body); Assert.Contains("client_secret=test-secret", body);
        http.Requests.Clear();
        await new OAuthClient(http).ExchangeAsync(CloudProvider.Microsoft, Client(CloudProvider.Microsoft), "c0de", "http://127.0.0.1:1/", "ver1fier", Now, default);
        Assert.Equal("https://login.microsoftonline.com/common/oauth2/v2.0/token", http.Requests.Single().Url);
        Assert.DoesNotContain("client_secret", http.Requests.Single().Body);
    }

    // ---- The sign-in flow and where tokens live ----

    [Fact]
    public async Task SignInOpensTheBrowserChecksTheStateAndKeepsOnlyTheRefreshTokenInTheVault()
    {
        var rig = new Rig();
        var account = await rig.Connect(CloudProvider.Google);
        Assert.Equal("me@example.invalid", account.Label); Assert.False(account.WriteAccess);
        Assert.StartsWith("https://accounts.google.com/", rig.Browser.Opened.Single());
        Assert.Contains("calendar.readonly", rig.Browser.Opened.Single());
        Assert.DoesNotContain("calendar.events", rig.Browser.Opened.Single());
        var stored = rig.Vault.Values.Single().Value;
        Assert.Contains("refresh-1", stored);
        Assert.DoesNotContain("access-", stored);
        Assert.Equal(account.Label, rig.Accounts.Account(CloudProvider.Google)!.Label);
    }

    [Fact]
    public async Task AMismatchedStateIsRefusedAndNothingIsStored()
    {
        var rig = new Rig();
        rig.Loopback.Reply = _ => new Dictionary<string, string> { ["code"] = "c", ["state"] = "forged" };
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => rig.Connect(CloudProvider.Microsoft));
        Assert.Equal(CloudFailure.InvalidResponse, e.Kind);
        Assert.Empty(rig.Vault.Values); Assert.Null(rig.Accounts.Account(CloudProvider.Microsoft));
        Assert.DoesNotContain(rig.Http.Requests, r => r.Url.Contains("/token"));
    }

    [Fact]
    public async Task DenyingInTheBrowserIsACancel()
    {
        var rig = new Rig();
        rig.Loopback.Reply = s => new Dictionary<string, string> { ["error"] = "access_denied", ["state"] = s };
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => rig.Connect(CloudProvider.Google));
        Assert.Equal(CloudFailure.Cancelled, e.Kind);
        Assert.Empty(rig.Vault.Values);
    }

    [Fact]
    public async Task WithoutAClientIdNothingOpensAndNothingIsSent()
    {
        var rig = new Rig();
        rig.Configured.Clear();
        Assert.False(rig.Accounts.IsConfigured(CloudProvider.Google));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => rig.Accounts.ConnectAsync(CloudProvider.Google, false));
        Assert.Equal(CloudFailure.NotConfigured, e.Kind); Assert.Equal("Not set up in this build.", e.Message);
        Assert.Empty(rig.Browser.Opened); Assert.Empty(rig.Http.Requests);
    }

    [Fact]
    public async Task AccessTokensAreCachedUntilNearExpiryThenRefreshedFromTheStoredToken()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Microsoft);
        rig.Http.Requests.Clear();
        var t1 = await rig.Accounts.AccessTokenAsync(CloudProvider.Microsoft);
        Assert.Empty(rig.Http.Requests); // still valid: cached from the sign-in
        rig.Clock = Now.AddMinutes(59.5);
        var t2 = await rig.Accounts.AccessTokenAsync(CloudProvider.Microsoft);
        Assert.NotEqual(t1, t2);
        var refresh = rig.Http.Requests.Single();
        Assert.Contains("grant_type=refresh_token", refresh.Body); Assert.Contains("refresh_token=refresh-1", refresh.Body); Assert.Contains("scope=", refresh.Body);
    }

    [Fact]
    public async Task ARevokedSignInMarksTheAccountSignInAgainButKeepsItListed()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Google);
        rig.Clock = Now.AddHours(2);
        rig.Http.Handler = _ => FakeHttp.Json("""{"error":"invalid_grant"}""", 400);
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => rig.Accounts.AccessTokenAsync(CloudProvider.Google));
        Assert.Equal(CloudFailure.SignIn, e.Kind);
        Assert.True(rig.Accounts.Account(CloudProvider.Google)!.NeedsReconnect);
    }

    [Fact]
    public async Task ARotatedRefreshTokenReplacesTheStoredOne()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Microsoft);
        rig.Clock = Now.AddHours(2);
        rig.Http.Handler = _ => FakeHttp.Json(TokenJson("fresh", "refresh-2", rig.Granted));
        await rig.Accounts.AccessTokenAsync(CloudProvider.Microsoft);
        Assert.Contains("refresh-2", rig.Vault.Values.Single().Value);
    }

    [Fact]
    public async Task DisconnectRemovesTheStoredTokenOnThisDevice()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Google);
        rig.Accounts.Disconnect(CloudProvider.Google);
        Assert.Empty(rig.Vault.Values); Assert.Null(rig.Accounts.Account(CloudProvider.Google));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => rig.Accounts.AccessTokenAsync(CloudProvider.Google));
        Assert.Equal(CloudFailure.SignIn, e.Kind);
    }

    [Fact]
    public async Task AccountsComeBackFromTheVaultAfterARestart()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Google, write: true);
        var again = new CloudAccounts(rig.Http, rig.Api, rig.Vault, p => Client(p), rig.Loopback, rig.Browser, () => rig.Clock);
        var account = again.Account(CloudProvider.Google)!;
        Assert.Equal("me@example.invalid", account.Label); Assert.True(account.WriteAccess);
        Assert.Null(again.Account(CloudProvider.Microsoft));
    }

    [Fact]
    public async Task AnAccountThatHasWriteAccessKeepsItWhenSigningInAgainForReading()
    {
        var rig = new Rig();
        await rig.Connect(CloudProvider.Microsoft, write: true);
        rig.Browser.Opened.Clear();
        rig.Granted = "offline_access Calendars.ReadWrite";
        await rig.Accounts.ConnectAsync(CloudProvider.Microsoft, false);
        Assert.Contains("Calendars.ReadWrite", rig.Browser.Opened.Single());
    }

    [Fact]
    public void FilesInTheVaultAreNotPlainText()
    {
        // The app wires FileSecretVault with the Windows DPAPI protector (current user); here the format and the key binding are checked with a reversible fake.
        var dir = Path.Combine(Path.GetTempPath(), "taskfold-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new FileSecretVault(dir, new XorProtector());
            vault.Set("calendar.oauth.google", "{\"refresh\":\"r-secret\"}");
            var raw = File.ReadAllBytes(Directory.GetFiles(dir).Single());
            Assert.DoesNotContain("r-secret", System.Text.Encoding.UTF8.GetString(raw));
            Assert.Contains("r-secret", vault.Get("calendar.oauth.google"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    sealed class XorProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain, byte[] entropy) => plain.Select(b => (byte)(b ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] data, byte[] entropy) => data.Select(b => (byte)(b ^ 0x5A)).ToArray();
    }
}
