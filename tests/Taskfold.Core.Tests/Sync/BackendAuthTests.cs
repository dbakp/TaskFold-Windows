using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class BackendAuthTests
{
    [Fact]
    public async Task SignInPostsNormalizedCredentialsWithoutAnAuthorizationHeader()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=password", 200, fx.TokenResponse("acc", "ref"));

        var session = await fx.Backend.SignInAsync("  Ada@Example.TEST ", "correct horse battery");

        var request = Assert.Single(fx.Http.Requests);
        Assert.Equal("POST", request.Method.Method);
        Assert.Equal("https://example.test/auth/v1/token?grant_type=password", request.Url);
        Assert.Equal("anon-key", request.Header("apikey"));
        Assert.Null(request.Header("Authorization"));
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal("""{"email":"ada@example.test","password":"correct horse battery"}""", request.Body);
        Assert.Equal("acc", session.AccessToken);
        Assert.Same(session, fx.Backend.Session);
        Assert.True(fx.Backend.IsSignedIn);
    }

    [Fact]
    public async Task SignInPersistsTheSessionToTheVault()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=password", 200, fx.TokenResponse("acc", "ref"));
        await fx.Backend.SignInAsync("a@b.test", "pppppppppppp");
        Assert.Equal("acc", fx.Vault.Stored!.AccessToken);
        Assert.Equal(1, fx.Vault.Saves);
    }

    [Fact]
    public async Task SignInRaisesSessionChangedAndBumpsTheGeneration()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=password", 200, fx.TokenResponse("acc", "ref"));
        var seen = new List<Session?>();
        fx.Backend.SessionChanged += seen.Add;
        var before = fx.Backend.SessionGeneration;
        await fx.Backend.SignInAsync("a@b.test", "pppppppppppp");
        Assert.Single(seen);
        Assert.Equal(before + 1, fx.Backend.SessionGeneration);
    }

    [Fact]
    public async Task WrongPasswordIsClassifiedAsInvalidCredentials()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token", 400, """{"error_code":"invalid_credentials","msg":"Invalid login credentials"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SignInAsync("a@b.test", "nope"));
        Assert.Equal(BackendErrorKind.InvalidCredentials, e.Kind);
        Assert.Null(fx.Backend.Session);
        Assert.Equal(0, fx.Vault.Saves);
    }

    [Fact]
    public async Task SignInWithAnIncompleteResponseIsRejected()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token", 200, """{"access_token":"a"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SignInAsync("a@b.test", "pppppppppppp"));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }

    [Fact]
    public async Task SignUpSendsTheDisplayNameAsUserData()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/signup", 200, fx.TokenResponse("acc", "ref"));
        var outcome = await fx.Backend.SignUpAsync("New@Example.test", "pppppppppppp", " Ada L ");
        Assert.Equal(SignUpOutcome.SignedIn, outcome);
        var request = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/auth/v1/signup", request.Url);
        var body = request.Json;
        Assert.Equal("new@example.test", body.Str("email"));
        Assert.Equal("Ada L", body.Obj("data")!.Str("full_name"));
        Assert.Equal("Ada L", body.Obj("data")!.Str("name"));
        Assert.True(fx.Backend.IsSignedIn);
    }

    [Fact]
    public async Task SignUpWithoutADisplayNameSendsNoData()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/signup", 200, fx.TokenResponse("acc", "ref"));
        await fx.Backend.SignUpAsync("new@example.test", "pppppppppppp");
        Assert.False(fx.Http.Requests[0].Json.ContainsKey("data"));
    }

    [Fact]
    public async Task SignUpThatNeedsConfirmationDoesNotSignIn()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/signup", 200, """{"id":"u-1","email":"new@example.test","confirmation_sent_at":"2026-01-01T00:00:00Z"}""");
        var outcome = await fx.Backend.SignUpAsync("new@example.test", "pppppppppppp");
        Assert.Equal(SignUpOutcome.ConfirmationRequired, outcome);
        Assert.False(fx.Backend.IsSignedIn);
    }

    [Fact]
    public async Task SignUpOfAnExistingEmailIsClassified()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/signup", 422, """{"error_code":"user_already_exists","msg":"User already registered"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SignUpAsync("a@b.test", "pppppppppppp"));
        Assert.Equal(BackendErrorKind.AlreadyRegistered, e.Kind);
    }

    [Fact]
    public async Task VerifySignupPostsTheSixDigitCodeAndSignsIn()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/verify", 200, fx.TokenResponse("acc", "ref"));
        await fx.Backend.VerifySignupAsync("A@B.test", "12 34-56");
        var request = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/auth/v1/verify", request.Url);
        Assert.Equal("""{"type":"signup","email":"a@b.test","token":"123456"}""", request.Body);
        Assert.True(fx.Backend.IsSignedIn);
    }

    [Fact]
    public async Task VerifyRecoveryUsesTheRecoveryType()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/verify", 200, fx.TokenResponse("acc", "ref"));
        await fx.Backend.VerifyRecoveryAsync("a@b.test", "654321");
        Assert.Equal("recovery", fx.Http.Requests[0].Json.Str("type"));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("")]
    [InlineData("abcdef")]
    public async Task ACodeWithoutSixDigitsNeverReachesTheServer(string code)
    {
        await using var fx = new Fx(signedIn: false);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.VerifySignupAsync("a@b.test", code));
        Assert.Equal(BackendErrorKind.ExpiredCode, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("12-34-56", "123456")]
    [InlineData("12345678", "123456")]
    [InlineData("a1b2c3d4e5f6", "123456")]
    [InlineData("", "")]
    public void CodesKeepOnlyTheFirstSixDigits(string input, string expected) => Assert.Equal(expected, Backend.NormalizeCode(input));

    [Fact]
    public async Task ResendConfirmationPostsTheSignupType()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/resend", 200);
        await fx.Backend.ResendConfirmationAsync("A@b.test");
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("""{"type":"signup","email":"a@b.test"}""", r.Body);
        Assert.Null(r.Header("Authorization"));
    }

    [Fact]
    public async Task PasswordResetPostsRecover()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/recover", 200);
        await fx.Backend.SendPasswordResetAsync("A@b.test");
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/auth/v1/recover", r.Url);
        Assert.Equal("""{"email":"a@b.test"}""", r.Body);
    }

    [Fact]
    public async Task EmailRateLimitIsDistinguishedFromGeneralRateLimit()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/recover", 429, """{"error_code":"over_email_send_rate_limit","msg":"email rate limit exceeded"}""", once: true);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendPasswordResetAsync("a@b.test"));
        Assert.Equal(BackendErrorKind.EmailRateLimited, e.Kind);
        Assert.True(e.IsTransient);
        fx.Http.Reply("POST", "/auth/v1/recover", 429, """{"msg":"slow down"}""");
        var g = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendPasswordResetAsync("a@b.test"));
        Assert.Equal(BackendErrorKind.RateLimited, g.Kind);
    }

    [Fact]
    public async Task UpdateUserPutsEmailAndPasswordWithAuthorization()
    {
        await using var fx = new Fx();
        fx.Http.Reply("PUT", "/auth/v1/user", 200, "{}");
        await fx.Backend.UpdateUserAsync(email: "New@B.test", password: "another long one");
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("PUT", r.Method.Method);
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal("""{"email":"new@b.test","password":"another long one"}""", r.Body);
    }

    [Fact]
    public async Task UpdateUserWithNothingToChangeSendsNothing()
    {
        await using var fx = new Fx();
        await fx.Backend.UpdateUserAsync();
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ChangePasswordProvesTheCurrentPasswordThenSetsTheNewOne()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=password", 200, fx.TokenResponse("proof-token", "proof-refresh"));
        fx.Http.Reply("PUT", "/auth/v1/user", 200);
        await fx.Backend.ChangePasswordAsync("the old password", "a brand new password");

        Assert.Equal(2, fx.Http.Requests.Count);
        var proof = fx.Http.Requests[0];
        Assert.Equal("""{"email":"ada@example.test","password":"the old password"}""", proof.Body);
        var put = fx.Http.Requests[1];
        Assert.Equal("Bearer proof-token", put.Header("Authorization"));
        Assert.Equal("""{"password":"a brand new password"}""", put.Body);
        Assert.Equal("proof-token", fx.Backend.Session!.AccessToken);
    }

    [Theory]
    [InlineData("old password", "short")]
    [InlineData("", "a brand new password")]
    [InlineData("same password!", "same password!")]
    public async Task ChangePasswordValidatesBeforeAnyRequest(string current, string next)
    {
        await using var fx = new Fx();
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ChangePasswordAsync(current, next));
        Assert.Equal(BackendErrorKind.InvalidRequest, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ChangePasswordRejectsAProofForAnotherAccount()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=password", 200, fx.TokenResponse("x", "y", account: "99999999-0000-4000-8000-000000000000"));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ChangePasswordAsync("the old password", "a brand new password"));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
        Assert.Equal("access-1", fx.Backend.Session!.AccessToken);
        Assert.Equal(0, fx.Http.Count("PUT", "/auth/v1/user"));
    }

    [Fact]
    public async Task RefreshUserGetsTheUserAndKeepsTheTokens()
    {
        await using var fx = new Fx();
        var user = Fx.User(); user["user_metadata"] = new JsonObject { ["avatar_url"] = "https://a.example/x.png" };
        fx.Http.Reply("GET", "/auth/v1/user", 200, user.ToJsonString());
        var fresh = await fx.Backend.RefreshUserAsync();
        Assert.Equal("https://a.example/x.png", fresh.UserMetadata!.Str("avatar_url"));
        Assert.Equal("access-1", fx.Backend.Session!.AccessToken);
        Assert.Equal("https://a.example/x.png", fx.Vault.Stored!.User.UserMetadata!.Str("avatar_url"));
    }

    [Fact]
    public async Task GoogleProviderStateIsReadUnauthenticatedAndCachedForADay()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("GET", "/auth/v1/settings", 200, """{"external":{"google":true,"email":true}}""");
        Assert.Equal(ProviderState.Available, await fx.Backend.GetGoogleProviderStateAsync());
        Assert.Equal(ProviderState.Available, await fx.Backend.GetGoogleProviderStateAsync());
        Assert.Equal(1, fx.Http.Count("GET", "/auth/v1/settings"));
        Assert.Null(fx.Http.Requests[0].Header("Authorization"));

        fx.Time.Advance(TimeSpan.FromHours(25));
        fx.Http.Clear();
        fx.Http.Reply("GET", "/auth/v1/settings", 200, """{"external":{"google":false}}""");
        Assert.Equal(ProviderState.Unavailable, await fx.Backend.GetGoogleProviderStateAsync());
    }

    [Fact]
    public async Task GoogleProviderStateIsUnknownWhenTheCheckFailsAndNothingIsCached()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("GET", "/auth/v1/settings", 503, "{}");
        Assert.Equal(ProviderState.Unknown, await fx.Backend.GetGoogleProviderStateAsync());
    }

    [Fact]
    public async Task GoogleProviderStateFallsBackToTheLastAnswerWhenARefreshFails()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("GET", "/auth/v1/settings", 200, """{"external":{"google":true}}""", once: true);
        await fx.Backend.GetGoogleProviderStateAsync();
        fx.Time.Advance(TimeSpan.FromHours(30));
        fx.Http.Reply("GET", "/auth/v1/settings", 500, "{}");
        Assert.Equal(ProviderState.Available, await fx.Backend.GetGoogleProviderStateAsync());
    }

    [Fact]
    public async Task GoogleCodeExchangeUsesPkceGrant()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=pkce", 200, fx.TokenResponse("g-acc", "g-ref"));
        await fx.Backend.ExchangeGoogleCodeAsync("the-code", "the-verifier");
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("""{"auth_code":"the-code","code_verifier":"the-verifier"}""", r.Body);
        Assert.Equal("g-acc", fx.Backend.Session!.AccessToken);
    }

    [Fact]
    public async Task CompleteGoogleSignInParsesTheCallbackUrl()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=pkce", 200, fx.TokenResponse("g-acc", "g-ref"));
        await fx.Backend.CompleteGoogleSignInAsync("taskfold://auth/callback?code=xyz", "ver");
        Assert.Equal("xyz", fx.Http.Requests[0].Json.Str("auth_code"));
    }

    [Fact]
    public async Task CompleteGoogleSignInRefusesACallbackWithAnError()
    {
        await using var fx = new Fx(signedIn: false);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.CompleteGoogleSignInAsync("taskfold://auth/callback?error=access_denied", "ver"));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task AuthorizeUrlIsBuiltFromTheConfig()
    {
        await using var fx = new Fx(signedIn: false);
        var url = fx.Backend.BuildGoogleAuthorizeUrl("abc");
        Assert.StartsWith("https://example.test/auth/v1/authorize?provider=google&redirect_to=", url);
        Assert.Contains("code_challenge=abc", url);
    }

    [Fact]
    public async Task LogoutCallsTheServerBestEffortThenClearsTheSession()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/auth/v1/logout?scope=local", 204, "");
        await fx.Backend.LogoutAsync();
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Null(fx.Backend.Session);
        Assert.Equal(1, fx.Vault.Clears);
    }

    [Fact]
    public async Task LogoutStillClearsWhenTheServerCannotBeReached()
    {
        await using var fx = new Fx();
        fx.Http.Fail("POST", "/auth/v1/logout", new HttpRequestException("offline"));
        await fx.Backend.LogoutAsync();
        Assert.Null(fx.Backend.Session);
        Assert.Equal(1, fx.Vault.Clears);
    }

    [Fact]
    public async Task ClearSessionNeverContactsTheServer()
    {
        await using var fx = new Fx();
        var seen = new List<Session?>();
        fx.Backend.SessionChanged += seen.Add;
        await fx.Backend.ClearSessionAsync();
        Assert.Empty(fx.Http.Requests);
        Assert.Null(Assert.Single(seen));
    }

    [Fact]
    public async Task RestoreSessionLoadsFromTheVault()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Vault.Stored = fx.MakeSession("stored-access", "stored-refresh");
        var restored = await fx.Backend.RestoreSessionAsync();
        Assert.Equal("stored-access", restored!.AccessToken);
        Assert.Equal("stored-access", fx.Backend.Session!.AccessToken);
    }

    [Fact]
    public async Task RestoreSessionWithAnEmptyVaultStaysSignedOut()
    {
        await using var fx = new Fx(signedIn: false);
        Assert.Null(await fx.Backend.RestoreSessionAsync());
        Assert.False(fx.Backend.IsSignedIn);
    }

    [Fact]
    public async Task AnUnauthenticatedCallNeverCarriesABearerEvenWhenSignedIn()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/auth/v1/settings", 200, """{"external":{"google":true}}""");
        await fx.Backend.GetGoogleProviderStateAsync();
        Assert.Null(fx.Http.Requests[0].Header("Authorization"));
        Assert.Equal("anon-key", fx.Http.Requests[0].Header("apikey"));
    }

    [Fact]
    public async Task AnUnreachableServerIsReportedAsOffline()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Fail("POST", "/auth/v1/token", new HttpRequestException("no route"));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SignInAsync("a@b.test", "pppppppppppp"));
        Assert.Equal(BackendErrorKind.Offline, e.Kind);
        Assert.True(e.IsTransient);
    }

    [Fact]
    public async Task ARequestThatTakesLongerThanThirtySecondsTimesOut()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Hang("POST", "/auth/v1/token");
        var task = fx.Backend.SignInAsync("a@b.test", "pppppppppppp");
        await Wait.Until(() => fx.Http.Requests.Count == 1, "the request to start");
        await Wait.Until(() => fx.Time.PendingTimers > 0, "the timeout timer");
        fx.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(task.IsCompleted);
        fx.Time.Advance(TimeSpan.FromSeconds(2));
        var e = await Assert.ThrowsAsync<BackendException>(() => task);
        Assert.Equal(BackendErrorKind.Transient, e.Kind);
        Assert.Equal("timeout", e.Code);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsATimeout()
    {
        await using var fx = new Fx(signedIn: false);
        fx.Http.Hang("POST", "/auth/v1/token");
        using var cts = new CancellationTokenSource();
        var task = fx.Backend.SignInAsync("a@b.test", "pppppppppppp", cts.Token);
        await Wait.Until(() => fx.Http.Requests.Count == 1, "the request to start");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Theory]
    [InlineData("http://example.org")]
    [InlineData("ftp://example.org")]
    [InlineData("not a url")]
    public async Task OnlyHttpsOrLoopbackEndpointsAreUsed(string url)
    {
        var handler = new FakeHandler();
        using var backend = new Backend(new BackendConfig(url, "k"), handler);
        var e = await Assert.ThrowsAsync<BackendException>(() => backend.SendPasswordResetAsync("a@b.test"));
        Assert.Equal(BackendErrorKind.Misconfigured, e.Kind);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ALoopbackHttpEndpointIsAllowedForLocalDevelopment()
    {
        var handler = new FakeHandler().Reply("POST", "/auth/v1/recover", 200);
        using var backend = new Backend(new BackendConfig("http://127.0.0.1:54321", "k"), handler);
        await backend.SendPasswordResetAsync("a@b.test");
        Assert.Equal("http://127.0.0.1:54321/auth/v1/recover", handler.Requests[0].Url);
    }

    [Theory]
    [InlineData(400, """{"error_code":"invalid_credentials","msg":"Invalid login credentials"}""", BackendErrorKind.InvalidCredentials)]
    [InlineData(400, """{"error_code":"email_not_confirmed","msg":"Email not confirmed"}""", BackendErrorKind.EmailNotConfirmed)]
    [InlineData(422, """{"msg":"User already registered"}""", BackendErrorKind.AlreadyRegistered)]
    [InlineData(429, """{"msg":"For security purposes, you can only request this after 56 seconds."}""", BackendErrorKind.EmailRateLimited)]
    [InlineData(429, """{"msg":"slow down"}""", BackendErrorKind.RateLimited)]
    [InlineData(500, """{"msg":"boom"}""", BackendErrorKind.Transient)]
    [InlineData(503, "", BackendErrorKind.Transient)]
    [InlineData(408, "", BackendErrorKind.Transient)]
    [InlineData(401, """{"message":"JWT expired","code":"PGRST301"}""", BackendErrorKind.AuthRequired)]
    [InlineData(409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: changed"}""", BackendErrorKind.Conflict)]
    [InlineData(400, """{"msg":"Token has expired or is invalid"}""", BackendErrorKind.ExpiredCode)]
    [InlineData(400, """{"msg":"something unexpected"}""", BackendErrorKind.Rejected)]
    public void ErrorsAreClassifiedByStatusAndBody(int status, string body, BackendErrorKind expected)
        => Assert.Equal(expected, BackendException.FromResponse(status, body).Kind);

    [Theory]
    [InlineData("refresh_token_not_found")]
    [InlineData("refresh_token_already_used")]
    [InlineData("session_not_found")]
    public void RevokedRefreshCodesRequireSignInAgain(string code)
    {
        var e = BackendException.FromResponse(400, $$"""{"error_code":"{{code}}","msg":"revoked"}""", isRefresh: true);
        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
        Assert.True(e.NeedsSignIn);
    }

    [Fact]
    public void FocusConflictsAreConflictsToo()
        => Assert.True(BackendException.FromResponse(400, """{"message":"TASKFOLD_FOCUS_CONFLICT: x"}""").IsConflict);

    [Fact]
    public void AuthFeedbackSpeaksPlainWords()
    {
        Assert.Contains("don't match", AuthFeedback.Text(BackendException.FromResponse(400, """{"error_code":"invalid_credentials"}""")));
        Assert.Contains("Can't reach", AuthFeedback.Text(new BackendException(BackendErrorKind.Offline, "x")));
    }
}
