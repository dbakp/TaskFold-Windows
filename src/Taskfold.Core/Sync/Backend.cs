using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What a sign-up answered.</summary>
public enum SignUpOutcome
{
    /// <summary>"Confirm email" is off; the new session is active.</summary>
    SignedIn,
    /// <summary>A six-digit code was emailed; verify it with <see cref="Backend.VerifySignupAsync"/>.</summary>
    ConfirmationRequired,
}

/// <summary>Which sign-in providers the hosted project offers. Only a definite "off" disables a button.</summary>
public enum ProviderState { Unknown, Available, Unavailable }

/// <summary>
/// Client for the Taskfold Supabase project: GoTrue auth, PostgREST reads and writes, storage and
/// realtime credentials. It is a port of the Mac <c>Backend</c>: one HTTP pipeline with a 90-second
/// early refresh, single-flight token refresh and a single retry after a 401. The transport is injected
/// so tests never touch the network.
/// </summary>
public sealed partial class Backend : IDisposable
{
    /// <summary>Normal request timeout.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Refresh the access token when it expires within this many seconds.</summary>
    public const double RefreshMarginSeconds = 90;

    readonly BackendConfig _config;
    readonly HttpClient _http;
    readonly ISessionVault? _vault;
    readonly TimeProvider _time;
    readonly object _gate = new();
    Session? _session;
    long _generation;
    Task<Session>? _refresh;
    (ProviderState Google, DateTimeOffset At)? _providers;

    /// <summary>Raised after the session changed: sign-in, refresh, profile hydration (a session) or sign-out (null).</summary>
    public event Action<Session?>? SessionChanged;

    /// <param name="config">Project URL and public key. The URL must be https (or a loopback address for local development).</param>
    /// <param name="handler">The transport. Null uses the platform default; tests inject a fake.</param>
    /// <param name="vault">Where sessions persist. Null keeps them in memory only.</param>
    /// <param name="time">Clock for expiry decisions and timeouts.</param>
    /// <param name="session">A session to start with (for example one just loaded from the vault).</param>
    public Backend(BackendConfig config, HttpMessageHandler? handler = null, ISessionVault? vault = null, TimeProvider? time = null, Session? session = null)
    {
        _config = config;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _vault = vault;
        _time = time ?? TimeProvider.System;
        _session = session;
    }

    public BackendConfig Config => _config;
    public TimeProvider Time => _time;
    public Session? Session => Volatile.Read(ref _session);
    public bool IsSignedIn => Session is not null;
    /// <summary>Changes on every sign-in and sign-out, not on token refresh.</summary>
    public long SessionGeneration => Interlocked.Read(ref _generation);

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------ transport

    Uri BuildUri(string path)
    {
        if (!Uri.TryCreate(_config.Url.TrimEnd('/') + path, UriKind.Absolute, out var uri))
            throw new BackendException(BackendErrorKind.Misconfigured, "The Supabase configuration is missing.");
        var local = uri.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !(local && uri.Scheme == Uri.UriSchemeHttp))
            throw new BackendException(BackendErrorKind.Misconfigured, "The Supabase configuration is missing.");
        return uri;
    }

    internal sealed record RawResponse(int Status, string Body);

    /// <summary>Sends one request through the shared pipeline and returns the body of a 2xx answer.</summary>
    internal async Task<string> RequestAsync(HttpMethod method, string path, JsonNode? body = null, bool authenticated = true,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default, bool retryAuth = true, TimeSpan? timeout = null, string? contentType = "application/json", byte[]? rawBody = null)
    {
        if (authenticated) await EnsureFreshAsync(ct).ConfigureAwait(false);
        Session? session = null;
        if (authenticated) session = Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
        var generation = SessionGeneration;
        var owner = session?.User.Id;

        using var request = new HttpRequestMessage(method, BuildUri(path));
        request.Headers.TryAddWithoutValidation("apikey", _config.Key);
        if (session is not null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session.AccessToken);
        if (headers is not null) foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        if (rawBody is not null)
        {
            request.Content = new ByteArrayContent(rawBody);
            if (contentType is not null) request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }
        else if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(Rec.Compact), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        RawResponse raw;
        using (var timeoutSource = new CancellationTokenSource(timeout ?? DefaultTimeout, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutSource.Token))
        {
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                raw = new RawResponse((int)response.StatusCode, text);
            }
            catch (HttpRequestException e) { throw BackendException.Offline(e); }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw BackendException.Timeout(e); }
        }

        if (authenticated && (generation != SessionGeneration || Session?.User.Id != owner)) throw new OperationCanceledException("The session changed while the request was running.");

        if (authenticated && raw.Status == 401 && retryAuth)
        {
            await ForceRefreshAsync(session!.AccessToken, ct).ConfigureAwait(false);
            return await RequestAsync(method, path, body, true, headers, ct, false, timeout, contentType, rawBody).ConfigureAwait(false);
        }
        if (raw.Status is >= 200 and < 300) return raw.Body;
        throw BackendException.FromResponse(raw.Status, raw.Body, isRefresh: !authenticated && path.StartsWith("/auth/v1/token?grant_type=refresh_token", StringComparison.Ordinal));
    }

    Task<string> PostAsync(string path, JsonNode? body, bool authenticated = true, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default, TimeSpan? timeout = null)
        => RequestAsync(HttpMethod.Post, path, body, authenticated, headers, ct, timeout: timeout);

    internal static string Escape(string value)
    {
        // Like Foundation's .alphanumerics: everything but letters and digits is percent-encoded.
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (b < 128 && char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ session state

    /// <summary>Loads the persisted session, if any, and makes it current.</summary>
    public async Task<Session?> RestoreSessionAsync(CancellationToken ct = default)
    {
        if (_vault is null) return Session;
        var loaded = await _vault.LoadAsync(ct).ConfigureAwait(false);
        lock (_gate) { if (loaded is not null) { _session = loaded; _generation++; } }
        return loaded;
    }

    /// <summary>Persists, then installs, a new session (sign-in, verification, Google exchange).</summary>
    public async Task AcceptSessionAsync(Session next, CancellationToken ct = default)
    {
        long gen;
        lock (_gate) { gen = ++_generation; _refresh = null; }
        if (_vault is not null) await _vault.SaveAsync(next, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_generation != gen) throw new OperationCanceledException("A newer sign-in replaced this one.");
            _session = next;
        }
        SessionChanged?.Invoke(next);
    }

    /// <summary>Clears the persisted and in-memory session without contacting the server.</summary>
    public async Task ClearSessionAsync(CancellationToken ct = default)
    {
        long gen;
        lock (_gate) { gen = ++_generation; _refresh = null; }
        if (_vault is not null) await _vault.ClearAsync(ct).ConfigureAwait(false);
        lock (_gate) { if (_generation != gen) return; _session = null; }
        SessionChanged?.Invoke(null);
    }

    /// <summary>
    /// Signs out: best-effort <c>POST /auth/v1/logout?scope=local</c> (failures are ignored), then clears the session.
    /// The Mac client only clears locally; the server call is an addition so the refresh token is revoked.
    /// </summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (Session is not null)
        {
            try { await RequestAsync(HttpMethod.Post, "/auth/v1/logout?scope=local", null, true, null, ct, retryAuth: false).ConfigureAwait(false); }
            catch (Exception e) when (e is BackendException) { }
        }
        await ClearSessionAsync(ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ refresh

    /// <summary>Refreshes the session when it expires within 90 seconds. Concurrent callers share one request.</summary>
    public Task EnsureFreshAsync(CancellationToken ct = default)
    {
        var current = Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Please sign in again.");
        if (!current.ExpiresWithin(_time.GetUtcNow(), RefreshMarginSeconds)) return Task.CompletedTask;
        return RefreshCoreAsync(current.AccessToken, ct);
    }

    /// <summary>Forces a refresh (after a 401). A caller holding an already-replaced token does not refresh again.</summary>
    public Task ForceRefreshAsync(string staleAccessToken, CancellationToken ct = default) => RefreshCoreAsync(staleAccessToken, ct);

    /// <summary>Returns a session whose access token is valid for at least 90 more seconds.</summary>
    public async Task<Session> GetFreshSessionAsync(CancellationToken ct = default)
    {
        await EnsureFreshAsync(ct).ConfigureAwait(false);
        return Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Please sign in again.");
    }

    async Task RefreshCoreAsync(string staleToken, CancellationToken ct)
    {
        Task<Session> task;
        lock (_gate)
        {
            var current = _session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Please sign in again.");
            if (current.AccessToken != staleToken) return; // someone already replaced it
            task = _refresh ??= Task.Run(() => RunRefreshAsync(current), CancellationToken.None);
        }
        await task.WaitAsync(ct).ConfigureAwait(false);
    }

    async Task<Session> RunRefreshAsync(Session current)
    {
        long gen = SessionGeneration;
        try
        {
            var text = await RequestAsync(HttpMethod.Post, "/auth/v1/token?grant_type=refresh_token", new JsonObject { ["refresh_token"] = current.RefreshToken }, authenticated: false, ct: CancellationToken.None).ConfigureAwait(false);
            var next = Session.TryParse(text, _time.GetUtcNow()) ?? throw new BackendException(BackendErrorKind.Rejected, "The sign-in response was incomplete. Please try again.");
            if (next.User.Id != current.User.Id) throw new BackendException(BackendErrorKind.Rejected, "The refreshed session belongs to another account.");
            // The refresh token rotated: it is durable before anything uses it.
            if (_vault is not null) await _vault.SaveAsync(next, CancellationToken.None).ConfigureAwait(false);
            lock (_gate)
            {
                if (_generation != gen) throw new OperationCanceledException("The session changed during refresh.");
                _session = next;
            }
            SessionChanged?.Invoke(next);
            return next;
        }
        catch (BackendException e) when (e.Kind == BackendErrorKind.AuthRequired && BackendException.IsRevokedRefreshCode(e.Code))
        {
            lock (_gate) { if (_refresh is not null) _refresh = null; }
            if (_generation == gen) await ClearSessionAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally { lock (_gate) { _refresh = null; } }
    }

    // ------------------------------------------------------------------ auth

    static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    async Task<Session?> TokenAsync(string path, JsonObject body, CancellationToken ct)
    {
        var text = await PostAsync(path, body, authenticated: false, ct: ct).ConfigureAwait(false);
        return Session.TryParse(text, _time.GetUtcNow());
    }

    /// <summary>Password sign-in: <c>POST /auth/v1/token?grant_type=password</c>. The session becomes current.</summary>
    public async Task<Session> SignInAsync(string email, string password, CancellationToken ct = default)
    {
        var next = await TokenAsync("/auth/v1/token?grant_type=password", new JsonObject { ["email"] = NormalizeEmail(email), ["password"] = password }, ct).ConfigureAwait(false)
            ?? throw new BackendException(BackendErrorKind.Rejected, "The sign-in response was incomplete. Please try again.");
        await AcceptSessionAsync(next, ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>
    /// Creates an account: <c>POST /auth/v1/signup</c>. An answer without a session means a six-digit
    /// email code must be verified.
    /// </summary>
    public async Task<SignUpOutcome> SignUpAsync(string email, string password, string? displayName = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["email"] = NormalizeEmail(email), ["password"] = password };
        if (displayName?.Trim() is { Length: > 0 } name) body["data"] = new JsonObject { ["full_name"] = name, ["name"] = name };
        var text = await PostAsync("/auth/v1/signup", body, authenticated: false, ct: ct).ConfigureAwait(false);
        var session = Session.TryParse(text, _time.GetUtcNow());
        if (session is not null) { await AcceptSessionAsync(session, ct).ConfigureAwait(false); return SignUpOutcome.SignedIn; }
        JsonObject? o = null;
        try { o = Rec.Parse(text) as JsonObject; } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { }
        var user = o?.Obj("user") ?? o;
        if (o is not null && o["access_token"] is null && !string.IsNullOrEmpty(user?.Str("id"))) return SignUpOutcome.ConfirmationRequired;
        throw new BackendException(BackendErrorKind.Rejected, "The sign-in response was incomplete. Please try again.");
    }

    /// <summary>Keeps only the ASCII digits of a pasted code, at most six.</summary>
    public static string NormalizeCode(string input) => new(input.Where(c => c is >= '0' and <= '9').Take(6).ToArray());

    /// <summary>Confirms a new account with the emailed code (<c>/verify</c> type signup). Signs in.</summary>
    public Task<Session> VerifySignupAsync(string email, string code, CancellationToken ct = default) => VerifyAsync("signup", email, code, ct);

    /// <summary>Verifies a password-recovery code (<c>/verify</c> type recovery). Signs in; then call <see cref="UpdateUserAsync"/>.</summary>
    public Task<Session> VerifyRecoveryAsync(string email, string code, CancellationToken ct = default) => VerifyAsync("recovery", email, code, ct);

    async Task<Session> VerifyAsync(string type, string email, string code, CancellationToken ct)
    {
        var digits = NormalizeCode(code);
        if (digits.Length != 6) throw new BackendException(BackendErrorKind.ExpiredCode, "Token has expired or is invalid");
        var next = await TokenAsync("/auth/v1/verify", new JsonObject { ["type"] = type, ["email"] = NormalizeEmail(email), ["token"] = digits }, ct).ConfigureAwait(false)
            ?? throw new BackendException(BackendErrorKind.ExpiredCode, "Token has expired or is invalid");
        await AcceptSessionAsync(next, ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>Sends the sign-up confirmation email again.</summary>
    public async Task ResendConfirmationAsync(string email, CancellationToken ct = default)
        => await PostAsync("/auth/v1/resend", new JsonObject { ["type"] = "signup", ["email"] = NormalizeEmail(email) }, false, ct: ct).ConfigureAwait(false);

    /// <summary>Starts a password reset: <c>POST /auth/v1/recover</c>.</summary>
    public async Task SendPasswordResetAsync(string email, CancellationToken ct = default)
        => await PostAsync("/auth/v1/recover", new JsonObject { ["email"] = NormalizeEmail(email) }, false, ct: ct).ConfigureAwait(false);

    /// <summary>Changes the signed-in user's email (the server sends a confirmation) or password: <c>PUT /auth/v1/user</c>.</summary>
    public async Task UpdateUserAsync(string? email = null, string? password = null, CancellationToken ct = default)
    {
        var body = new JsonObject();
        if (email is not null) body["email"] = NormalizeEmail(email);
        if (password is not null) body["password"] = password;
        if (body.Count == 0) return;
        await RequestAsync(HttpMethod.Put, "/auth/v1/user", body, true, null, ct).ConfigureAwait(false);
    }

    /// <summary>Proves the current password by signing in again with it, then sets the new one.</summary>
    public async Task ChangePasswordAsync(string current, string next, CancellationToken ct = default)
    {
        if (!PasswordRules.IsAcceptable(next)) throw BackendException.Invalid($"Use {PasswordRules.Requirement}.");
        if (string.IsNullOrEmpty(current)) throw BackendException.Invalid("Enter your current password.");
        if (current == next) throw BackendException.Invalid("Choose a password that differs from the current one.");
        var user = Session?.User;
        if (user?.Email is not { Length: > 0 } email) throw BackendException.Invalid("Sign in to change your password.");
        var proof = await TokenAsync("/auth/v1/token?grant_type=password", new JsonObject { ["email"] = NormalizeEmail(email), ["password"] = current }, ct).ConfigureAwait(false)
            ?? throw new BackendException(BackendErrorKind.Rejected, "Could not confirm your current password.");
        if (proof.User.Id != user.Id) throw new BackendException(BackendErrorKind.Rejected, "Use the same Taskfold account to continue.");
        await AcceptSessionAsync(proof, ct).ConfigureAwait(false);
        await UpdateUserAsync(password: next, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Re-reads the user (avatar and other metadata): <c>GET /auth/v1/user</c>. Tokens are kept.</summary>
    public async Task<SessionUser> RefreshUserAsync(CancellationToken ct = default)
    {
        var generation = SessionGeneration;
        var text = await RequestAsync(HttpMethod.Get, "/auth/v1/user", null, true, null, ct).ConfigureAwait(false);
        var user = Rec.Parse(text) as JsonObject ?? throw new BackendException(BackendErrorKind.Rejected, "The profile response was incomplete.");
        var fresh = new SessionUser(user);
        var current = Session;
        if (generation != SessionGeneration || current is null || current.User.Id != fresh.Id) throw new OperationCanceledException("The session changed.");
        // Keep the latest tokens: a refresh may have finished while the request ran.
        var updated = current.WithUser(fresh);
        if (_vault is not null) await _vault.SaveAsync(updated, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (generation != _generation || _session is null || _session.User.Id != fresh.Id) throw new OperationCanceledException("The session changed.");
            updated = _session.WithUser(fresh);
            _session = updated;
        }
        SessionChanged?.Invoke(updated);
        return fresh;
    }

    /// <summary>
    /// Whether Google sign-in is switched on: unauthenticated <c>GET /auth/v1/settings</c>, cached for
    /// 24 hours. A failed check falls back to the last answer, else <see cref="ProviderState.Unknown"/>.
    /// </summary>
    public async Task<ProviderState> GetGoogleProviderStateAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var cached = _providers;
        if (cached is { } c && now - c.At >= TimeSpan.Zero && now - c.At < TimeSpan.FromHours(24)) return c.Google;
        try
        {
            var text = await RequestAsync(HttpMethod.Get, "/auth/v1/settings", null, false, null, ct).ConfigureAwait(false);
            var google = (Rec.Parse(text) as JsonObject)?.Obj("external") is { } ext && ext.TryGetPropertyValue("google", out var g) && g is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var on)
                ? (on ? ProviderState.Available : ProviderState.Unavailable) : ProviderState.Unknown;
            if (google != ProviderState.Unknown) _providers = (google, now);
            return google == ProviderState.Unknown ? cached?.Google ?? ProviderState.Unknown : google;
        }
        catch (BackendException) { return cached?.Google ?? ProviderState.Unknown; }
    }

    /// <summary>Exchanges a Google authorization code: <c>POST /auth/v1/token?grant_type=pkce</c>. Signs in.</summary>
    public async Task<Session> ExchangeGoogleCodeAsync(string code, string verifier, CancellationToken ct = default)
    {
        var next = await TokenAsync("/auth/v1/token?grant_type=pkce", new JsonObject { ["auth_code"] = code, ["code_verifier"] = verifier }, ct).ConfigureAwait(false)
            ?? throw new BackendException(BackendErrorKind.Rejected, "Google sign-in didn't finish. Try again, or use email.");
        await AcceptSessionAsync(next, ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>The browser URL for Google sign-in with the given PKCE challenge.</summary>
    public string BuildGoogleAuthorizeUrl(string challenge) => GooglePkce.AuthorizeUrl(_config, challenge);

    /// <summary>Completes Google sign-in from the callback URL the browser returned.</summary>
    public async Task<Session> CompleteGoogleSignInAsync(string callbackUrl, string verifier, CancellationToken ct = default)
    {
        var code = OAuthCallback.ParseCode(callbackUrl) ?? throw new BackendException(BackendErrorKind.Rejected, "Sign-in did not return to Taskfold. Please try again.");
        return await ExchangeGoogleCodeAsync(code, verifier, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ profile and avatar

    /// <summary>Reads the signed-in user's own profile row, or null when none exists.</summary>
    public async Task<JsonObject?> GetOwnProfileAsync(CancellationToken ct = default)
    {
        var id = (Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in first.")).User.Id;
        var text = await RequestAsync(HttpMethod.Get, "/rest/v1/profiles?user_id=eq." + Escape(id) + "&select=*&limit=1", null, true, null, ct).ConfigureAwait(false);
        return Rec.ParseArray(text).OfType<JsonObject>().FirstOrDefault();
    }

    /// <summary>
    /// Uploads a JPEG to <c>avatars/{userId}/{UUID}.jpg</c> and returns its public URL. Storage allows
    /// writes only into the folder named by the user id.
    /// </summary>
    public async Task<string> UploadAvatarAsync(byte[] jpeg, CancellationToken ct = default)
    {
        await EnsureFreshAsync(ct).ConfigureAwait(false);
        var session = Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to change your photo.");
        var path = session.User.Id + "/" + Guid.NewGuid().ToString("D").ToUpperInvariant() + ".jpg";
        try
        {
            await RequestAsync(HttpMethod.Post, "/storage/v1/object/avatars/" + path, null, true, null, ct, rawBody: jpeg, contentType: "image/jpeg").ConfigureAwait(false);
        }
        catch (BackendException e) when (e.Kind == BackendErrorKind.Rejected)
        {
            throw new BackendException(BackendErrorKind.Rejected, "Your photo could not be uploaded. Please try again.", e.StatusCode, e.Code, e.ServerMessage, e);
        }
        return _config.Url.TrimEnd('/') + "/storage/v1/object/public/avatars/" + path;
    }
}
