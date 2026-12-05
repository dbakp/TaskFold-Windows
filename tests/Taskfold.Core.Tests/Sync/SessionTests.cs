using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class SessionTests
{
    static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    static string NewTempPath() => Path.Combine(Path.GetTempPath(), "taskfold-vault-" + Guid.NewGuid().ToString("N"), "session.bin");

    [Fact]
    public void ParsesATokenResponseAndDerivesExpiryFromExpiresIn()
    {
        var json = new JsonObject { ["access_token"] = "a", ["refresh_token"] = "r", ["expires_in"] = 120, ["user"] = Fx.User() }.ToJsonString();
        var session = Session.TryParse(json, Now)!;
        Assert.Equal("a", session.AccessToken);
        Assert.Equal("r", session.RefreshToken);
        Assert.Equal(Now.ToUnixTimeSeconds() + 120, session.ExpiresAt, 1);
        Assert.Equal(Fx.Account, session.User.Id);
    }

    [Fact]
    public void ExpiresInDefaultsToOneHourAndExpiresAtWins()
    {
        var bare = Session.TryParse(new JsonObject { ["access_token"] = "a", ["refresh_token"] = "r", ["user"] = Fx.User() }.ToJsonString(), Now)!;
        Assert.Equal(Now.ToUnixTimeSeconds() + 3600, bare.ExpiresAt, 1);
        var explicitAt = Session.TryParse(new JsonObject { ["access_token"] = "a", ["refresh_token"] = "r", ["expires_at"] = 1234.0, ["expires_in"] = 99, ["user"] = Fx.User() }.ToJsonString(), Now)!;
        Assert.Equal(1234.0, explicitAt.ExpiresAt);
    }

    [Theory]
    [InlineData("""{"refresh_token":"r","user":{"id":"u"}}""")]
    [InlineData("""{"access_token":"a","user":{"id":"u"}}""")]
    [InlineData("""{"access_token":"a","refresh_token":"r"}""")]
    [InlineData("""{"access_token":"a","refresh_token":"r","user":{"email":"x"}}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void IncompletePayloadsAreRejected(string json) => Assert.Null(Session.TryParse(json, Now));

    [Fact]
    public void RoundTripsThroughJsonKeepingUnknownUserKeys()
    {
        var user = Fx.User(); user["future_key"] = new JsonObject { ["n"] = 9007199254740993123 };
        var original = new Session("a", "r", 5000, new SessionUser(user));
        var back = Session.TryParse(original.ToJson().ToJsonString(), Now)!;
        Assert.Equal(5000, back.ExpiresAt);
        Assert.Contains("9007199254740993123", back.ToJson().ToJsonString());
    }

    [Fact]
    public void ExpiryMarginIsNinetySeconds()
    {
        var at = Now.ToUnixTimeSeconds();
        var user = new SessionUser(Fx.User());
        Assert.True(new Session("a", "r", at + 89, user).ExpiresWithin(Now));
        Assert.False(new Session("a", "r", at + 91, user).ExpiresWithin(Now));
        Assert.True(new Session("a", "r", at - 5, user).ExpiresWithin(Now));
    }

    [Fact]
    public void GoogleAvatarComesOnlyFromGoogleIdentitiesOverHttps()
    {
        var google = Fx.User();
        google["app_metadata"] = new JsonObject { ["provider"] = "google" };
        google["user_metadata"] = new JsonObject { ["picture"] = "https://lh3.example/photo.jpg" };
        Assert.Equal("https://lh3.example/photo.jpg", new SessionUser(google).GoogleAvatarUrl);

        var insecure = google.Clone(); insecure["user_metadata"] = new JsonObject { ["picture"] = "http://lh3.example/photo.jpg" };
        Assert.Null(new SessionUser(insecure).GoogleAvatarUrl);

        var email = Fx.User(); email["user_metadata"] = new JsonObject { ["avatar_url"] = "https://x.example/a.png" };
        Assert.Null(new SessionUser(email).GoogleAvatarUrl);
    }

    [Fact]
    public async Task VaultRoundTripsAndClears()
    {
        var path = NewTempPath();
        var vault = new FileSessionVault(path);
        Assert.Null(await vault.LoadAsync());
        var session = new Session("a1", "r1", Now.ToUnixTimeSeconds() + 100, new SessionUser(Fx.User()));
        await vault.SaveAsync(session);
        var loaded = await vault.LoadAsync();
        Assert.Equal("a1", loaded!.AccessToken);
        Assert.Equal("r1", loaded.RefreshToken);
        await vault.ClearAsync();
        Assert.Null(await vault.LoadAsync());
        Assert.False(File.Exists(path));
        await vault.ClearAsync(); // clearing nothing is fine
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public async Task VaultFileIsReadableOnlyByItsOwnerOutsideWindows()
    {
        if (OperatingSystem.IsWindows()) return; // Windows protects the bytes with DPAPI instead.
        var path = NewTempPath();
        var vault = new FileSessionVault(path);
        await vault.SaveAsync(new Session("a", "r", 1, new SessionUser(Fx.User())));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        // A later save keeps the mode.
        await vault.SaveAsync(new Session("a2", "r2", 1, new SessionUser(Fx.User())));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public async Task VaultSavesAreAtomicAndLeaveNoTempFiles()
    {
        var path = NewTempPath();
        var vault = new FileSessionVault(path);
        for (var i = 0; i < 5; i++) await vault.SaveAsync(new Session("a" + i, "r" + i, 1, new SessionUser(Fx.User())));
        Assert.Equal("a4", (await vault.LoadAsync())!.AccessToken);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public async Task VaultTreatsAnEmptyOrGarbageFileAsNoSession()
    {
        var path = NewTempPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var vault = new FileSessionVault(path);
        await File.WriteAllBytesAsync(path, []);
        Assert.Null(await vault.LoadAsync());
        if (!OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(path, "garbage");
            Assert.Null(await vault.LoadAsync());
        }
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Theory]
    [InlineData("taskfold://auth/callback?code=abc123", "abc123")]
    [InlineData("taskfold://auth/callback?foo=1&code=a%2Db", "a-b")]
    [InlineData("taskfold://auth/callback?code=", null)]
    [InlineData("taskfold://auth/callback", null)]
    [InlineData("taskfold://auth/callback?error=access_denied&code=abc", null)]
    [InlineData("taskfold://auth/other?code=abc", null)]
    [InlineData("taskfold://evil/callback?code=abc", null)]
    [InlineData("https://auth/callback?code=abc", null)]
    [InlineData("not a url", null)]
    [InlineData("", null)]
    public void OAuthCallbackAcceptsOnlyTheTaskfoldCallback(string url, string? expected) => Assert.Equal(expected, OAuthCallback.ParseCode(url));

    [Fact]
    public void OAuthCallbackToleratesNull() => Assert.Null(OAuthCallback.ParseCode(null));

    [Fact]
    public void PkceChallengeMatchesTheRfc7636Vector()
        => Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", GooglePkce.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));

    [Fact]
    public void PkceVerifiersAreUniqueBase64UrlWithoutPadding()
    {
        var a = GooglePkce.CreateVerifier(); var b = GooglePkce.CreateVerifier();
        Assert.NotEqual(a, b);
        Assert.Equal(43, a.Length);
        Assert.DoesNotContain('=', a); Assert.DoesNotContain('+', a); Assert.DoesNotContain('/', a);
    }

    [Fact]
    public void AuthorizeUrlCarriesProviderRedirectAndS256Challenge()
    {
        var url = GooglePkce.AuthorizeUrl(Fx.Config, "CHAL-lenge");
        Assert.StartsWith("https://example.test/auth/v1/authorize?provider=google", url);
        Assert.Contains("redirect_to=taskfold%3A%2F%2Fauth%2Fcallback", url);
        Assert.Contains("code_challenge=CHAL-lenge", url);
        Assert.Contains("code_challenge_method=s256", url);
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("123456789", false)]
    [InlineData("1234567890", true)]
    [InlineData("a much longer passphrase", true)]
    [InlineData(null, false)]
    public void PasswordsNeedTenCharacters(string? password, bool ok) => Assert.Equal(ok, PasswordRules.IsAcceptable(password));
}
