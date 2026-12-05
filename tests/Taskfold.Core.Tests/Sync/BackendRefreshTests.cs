namespace Taskfold.Core.Tests;

public class BackendRefreshTests
{
    const string Refresh = "/auth/v1/token?grant_type=refresh_token";

    [Fact]
    public async Task AFreshTokenIsUsedAsIsWithoutRefreshing()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");
        await fx.Backend.GetOwnProfileAsync();
        Assert.Equal(0, fx.Http.Count("POST", Refresh));
    }

    [Fact]
    public async Task ATokenExpiringWithinNinetySecondsRefreshesBeforeTheRequest()
    {
        await using var fx = new Fx(lifetimeSeconds: 60);
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");

        await fx.Backend.GetOwnProfileAsync();

        Assert.Equal(2, fx.Http.Requests.Count);
        var refresh = fx.Http.Requests[0];
        Assert.Equal("POST", refresh.Method.Method);
        Assert.Equal("https://example.test/auth/v1/token?grant_type=refresh_token", refresh.Url);
        Assert.Equal("""{"refresh_token":"refresh-1"}""", refresh.Body);
        Assert.Null(refresh.Header("Authorization"));
        Assert.Equal("Bearer access-2", fx.Http.Requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task ATokenWithAComfortableMarginIsNotRefreshedJustBeforeTheLimit()
    {
        await using var fx = new Fx(lifetimeSeconds: 95);
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");
        await fx.Backend.GetOwnProfileAsync();
        Assert.Equal(0, fx.Http.Count("POST", Refresh));
        fx.Time.Advance(TimeSpan.FromSeconds(10)); // 85 s left: now inside the margin
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));
        await fx.Backend.GetOwnProfileAsync();
        Assert.Equal(1, fx.Http.Count("POST", Refresh));
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneRefresh()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        var gate = fx.Http.Hold("POST", Refresh);
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");

        var calls = Enumerable.Range(0, 6).Select(_ => fx.Backend.GetOwnProfileAsync()).ToList();
        await Wait.Until(() => fx.Http.Count("POST", Refresh) >= 1, "the refresh request");
        await Wait.Settle();
        Assert.Equal(1, fx.Http.Count("POST", Refresh));
        Assert.Equal(0, fx.Http.Count("GET", "/rest/v1/profiles"));

        gate.SetResult((200, fx.TokenResponse("access-2", "refresh-2")));
        await Task.WhenAll(calls);

        Assert.Equal(1, fx.Http.Count("POST", Refresh));
        Assert.Equal(6, fx.Http.Count("GET", "/rest/v1/profiles"));
        Assert.All(fx.Http.Matching("GET", "/rest/v1/profiles"), r => Assert.Equal("Bearer access-2", r.Header("Authorization")));
    }

    [Fact]
    public async Task A401RefreshesOnceAndRetriesTheSameRequestWithTheNewToken()
    {
        await using var fx = new Fx();
        fx.Http.ReplyWith("GET", "/rest/v1/profiles", r => r.Header("Authorization") == "Bearer access-1" ? (401, """{"message":"JWT expired","code":"PGRST301"}""") : (200, "[]"));
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));

        var profile = await fx.Backend.GetOwnProfileAsync();

        Assert.Null(profile);
        var calls = fx.Http.Requests.Select(r => r.Method.Method + " " + r.Path.Split('?')[0]).ToArray();
        Assert.Equal(["GET /rest/v1/profiles", "POST /auth/v1/token", "GET /rest/v1/profiles"], calls);
        Assert.Equal("Bearer access-2", fx.Http.Requests[2].Header("Authorization"));
        Assert.Equal(fx.Http.Requests[0].Path, fx.Http.Requests[2].Path);
    }

    [Fact]
    public async Task ASecond401AfterTheRetryIsSurfacedWithoutAnotherRefresh()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/profiles", 401, """{"message":"nope"}""");
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));

        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());

        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
        Assert.Equal(1, fx.Http.Count("POST", Refresh));
        Assert.Equal(2, fx.Http.Count("GET", "/rest/v1/profiles"));
    }

    [Fact]
    public async Task ConcurrentUnauthorizedAnswersTriggerASingleRefresh()
    {
        await using var fx = new Fx();
        var gate = fx.Http.Hold("POST", Refresh);
        fx.Http.ReplyWith("GET", "/rest/v1/profiles", r => r.Header("Authorization") == "Bearer access-1" ? (401, "{}") : (200, "[]"));

        var calls = Enumerable.Range(0, 4).Select(_ => fx.Backend.GetOwnProfileAsync()).ToList();
        await Wait.Until(() => fx.Http.Count("POST", Refresh) >= 1, "the refresh request");
        gate.SetResult((200, fx.TokenResponse("access-2", "refresh-2")));
        await Task.WhenAll(calls);

        Assert.Equal(1, fx.Http.Count("POST", Refresh));
    }

    [Fact]
    public async Task TheRotatedRefreshTokenIsDurableBeforeTheRetryUsesIt()
    {
        await using var fx = new Fx(lifetimeSeconds: 30);
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");

        await fx.Backend.GetOwnProfileAsync();

        var save = fx.Timeline.IndexOf("vault save access-2");
        var use = fx.Timeline.FindIndex(t => t.StartsWith("http GET /rest/v1/profiles", StringComparison.Ordinal));
        Assert.True(save >= 0, "the new session was persisted");
        Assert.True(save < use, "persisted before it was used");
        Assert.Equal("refresh-2", fx.Vault.Stored!.RefreshToken);
    }

    [Fact]
    public async Task ARevokedRefreshTokenClearsTheSessionAndAsksForSignIn()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        fx.Http.Reply("POST", Refresh, 400, """{"error_code":"refresh_token_not_found","msg":"Invalid Refresh Token: Refresh Token Not Found"}""");
        var cleared = 0;
        fx.Backend.SessionChanged += s => { if (s is null) cleared++; };

        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());

        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
        Assert.Null(fx.Backend.Session);
        Assert.Equal(1, fx.Vault.Clears);
        Assert.Equal(1, cleared);
        Assert.Equal(0, fx.Http.Count("GET", "/rest/v1/profiles"));
    }

    [Fact]
    public async Task ATransientRefreshFailureKeepsTheSession()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        fx.Http.Reply("POST", Refresh, 503, "{}");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());
        Assert.Equal(BackendErrorKind.Transient, e.Kind);
        Assert.Equal("access-1", fx.Backend.Session!.AccessToken);
        Assert.Equal(0, fx.Vault.Clears);
    }

    [Fact]
    public async Task AnOfflineRefreshKeepsTheSessionToo()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        fx.Http.Fail("POST", Refresh, new HttpRequestException("offline"));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());
        Assert.Equal(BackendErrorKind.Offline, e.Kind);
        Assert.NotNull(fx.Backend.Session);
    }

    [Fact]
    public async Task ARefreshThatReturnsAnotherAccountIsRefused()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("x", "y", account: "99999999-0000-4000-8000-000000000000"));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
        Assert.Equal("access-1", fx.Backend.Session!.AccessToken);
    }

    [Fact]
    public async Task ARefreshDoesNotChangeTheSessionGeneration()
    {
        await using var fx = new Fx(lifetimeSeconds: 10);
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2"));
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");
        var before = fx.Backend.SessionGeneration;
        await fx.Backend.GetOwnProfileAsync();
        Assert.Equal(before, fx.Backend.SessionGeneration);
    }

    [Fact]
    public async Task SigningOutWhileARequestIsInFlightCancelsItsResult()
    {
        await using var fx = new Fx();
        var gate = fx.Http.Hold("GET", "/rest/v1/profiles");
        var call = fx.Backend.GetOwnProfileAsync();
        await Wait.Until(() => fx.Http.Count("GET", "/rest/v1/profiles") == 1, "the request");
        await fx.Backend.ClearSessionAsync();
        gate.SetResult((200, "[]"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ARequestWithoutASessionNeedsSignIn()
    {
        await using var fx = new Fx(signedIn: false);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetOwnProfileAsync());
        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task GetFreshSessionReturnsTheRefreshedSession()
    {
        await using var fx = new Fx(lifetimeSeconds: 20);
        fx.Http.Reply("POST", Refresh, 200, fx.TokenResponse("access-2", "refresh-2", expiresIn: 3600));
        var session = await fx.Backend.GetFreshSessionAsync();
        Assert.Equal("access-2", session.AccessToken);
        Assert.False(session.ExpiresWithin(fx.Time.GetUtcNow()));
    }
}
