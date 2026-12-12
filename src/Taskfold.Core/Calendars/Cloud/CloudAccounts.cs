using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A connected cloud calendar account, as the page shows it. Tokens never appear here.</summary>
public sealed record CloudAccount(CloudProvider Provider, string Label, bool WriteAccess, bool NeedsReconnect = false);

/// <summary>
/// The signed-in Google and Microsoft accounts: browser sign-in (authorization code + PKCE, loopback redirect), the refresh token in the
/// DPAPI-protected secret vault (current user), and short-lived access tokens in memory only. Read access is requested first; write
/// access only when the person turns time blocks on.
/// </summary>
public sealed class CloudAccounts
{
    readonly ICloudCalendarApi api;
    readonly ISecretVault vault;
    readonly Func<CloudProvider, CloudClient?> clients;
    readonly OAuthClient oauth;
    readonly OAuthSignIn signIn;
    readonly Func<DateTimeOffset> clock;
    readonly object gate = new();
    readonly Dictionary<CloudProvider, SemaphoreSlim> locks = new() { [CloudProvider.Google] = new(1, 1), [CloudProvider.Microsoft] = new(1, 1) };
    readonly Dictionary<CloudProvider, (string Token, DateTimeOffset Expires)> access = new();
    readonly Dictionary<CloudProvider, CloudAccount?> accounts = new();
    readonly HashSet<CloudProvider> loaded = new();
    readonly HashSet<CloudProvider> needsReconnect = new();

    /// <summary>Creates the accounts service.</summary>
    public CloudAccounts(ICloudHttp http, ICloudCalendarApi api, ISecretVault vault, Func<CloudProvider, CloudClient?> clients, ILoopbackFactory loopback, IBrowserLauncher browser, Func<DateTimeOffset>? clock = null)
    {
        this.api = api; this.vault = vault; this.clients = clients; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        oauth = new OAuthClient(http);
        signIn = new OAuthSignIn(oauth, loopback, browser, this.clock);
    }

    /// <summary>Raised (on any thread) when an account was connected, disconnected or needs to sign in again.</summary>
    public event Action? Changed;

    /// <summary>The provider a sign-in is waiting on in the browser, or null.</summary>
    public CloudProvider? SigningIn { get; private set; }

    /// <summary>True when this build has a client id for the provider. Without one the button reads "Not set up in this build".</summary>
    public bool IsConfigured(CloudProvider provider) => clients(provider) is not null;

    static string Key(CloudProvider p) => "calendar.oauth." + p.Key();

    sealed record Stored(string Refresh, string Scope, string Label);

    Stored? Read(CloudProvider p)
    {
        try
        {
            if (vault.Get(Key(p)) is not { } text || JsonNode.Parse(text) is not JsonObject o) return null;
            return o.Str("refresh") is { Length: > 0 } r ? new Stored(r, o.Str("scope") ?? "", o.Str("label") ?? p.Title()) : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    void Write(CloudProvider p, Stored s) => vault.Set(Key(p), new JsonObject { ["refresh"] = s.Refresh, ["scope"] = s.Scope, ["label"] = s.Label }.ToJsonString());

    /// <summary>The connected account, or null.</summary>
    public CloudAccount? Account(CloudProvider provider)
    {
        lock (gate)
        {
            if (loaded.Add(provider)) accounts[provider] = Read(provider) is { } s ? new CloudAccount(provider, s.Label, provider.HasWrite(s.Scope)) : null;
            return accounts.TryGetValue(provider, out var a) && a is not null ? a with { NeedsReconnect = needsReconnect.Contains(provider) } : null;
        }
    }

    /// <summary>Every connected account.</summary>
    public IReadOnlyList<CloudAccount> Connected => CloudProviders.All.Select(Account).OfType<CloudAccount>().ToList();

    /// <summary>
    /// Signs in through the system browser. <paramref name="write"/> asks for the write scopes (time blocks); an account that already has write access keeps it.
    /// Cancelling <paramref name="cancel"/> closes the listener.
    /// </summary>
    public async Task<CloudAccount> ConnectAsync(CloudProvider provider, bool write, CancellationToken cancel = default)
    {
        var client = clients(provider) ?? throw new CloudCalendarException(CloudFailure.NotConfigured);
        var wantWrite = write || (Account(provider)?.WriteAccess ?? false);
        var scopes = wantWrite ? provider.WriteScopes() : provider.ReadScopes();
        lock (gate) SigningIn = provider;
        Changed?.Invoke();
        try
        {
            var tokens = await signIn.RunAsync(provider, client, scopes, cancel).ConfigureAwait(false);
            if (tokens.RefreshToken is not { } refresh) throw new CloudCalendarException(CloudFailure.InvalidResponse, "The service did not allow Taskfold to stay signed in. Try again.");
            var granted = string.IsNullOrWhiteSpace(tokens.Scope) ? string.Join(' ', scopes) : tokens.Scope;
            var calendars = await api.ListCalendarsAsync(provider, tokens.AccessToken, cancel).ConfigureAwait(false);
            var label = CloudCalendarApi.AccountLabel(calendars) ?? provider.Title();
            Write(provider, new Stored(refresh, granted, label));
            lock (gate)
            {
                access[provider] = (tokens.AccessToken, tokens.ExpiresAt);
                accounts[provider] = new CloudAccount(provider, label, provider.HasWrite(granted)); loaded.Add(provider); needsReconnect.Remove(provider);
            }
            return Account(provider)!;
        }
        finally { lock (gate) SigningIn = null; Changed?.Invoke(); }
    }

    /// <summary>Signs out on this device: the stored refresh token and the access token are removed.</summary>
    public void Disconnect(CloudProvider provider)
    {
        vault.Remove(Key(provider));
        lock (gate) { access.Remove(provider); accounts[provider] = null; loaded.Add(provider); needsReconnect.Remove(provider); }
        Changed?.Invoke();
    }

    /// <summary>A valid access token: the cached one, or a fresh one from the refresh token. A revoked sign-in marks the account "sign in again".</summary>
    public async Task<string> AccessTokenAsync(CloudProvider provider, bool force = false, CancellationToken cancel = default)
    {
        var mutex = locks[provider];
        await mutex.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (gate) if (!force && access.TryGetValue(provider, out var hit) && hit.Expires > clock().AddMinutes(1)) return hit.Token;
            var client = clients(provider) ?? throw new CloudCalendarException(CloudFailure.NotConfigured);
            var stored = Read(provider) ?? throw new CloudCalendarException(CloudFailure.SignIn);
            OAuthTokens tokens;
            try { tokens = await oauth.RefreshAsync(provider, client, stored.Refresh, provider.HasWrite(stored.Scope) ? provider.WriteScopes() : provider.ReadScopes(), clock(), cancel).ConfigureAwait(false); }
            catch (CloudCalendarException e) when (e.Kind == CloudFailure.SignIn)
            {
                lock (gate) needsReconnect.Add(provider);
                Changed?.Invoke();
                throw;
            }
            if (tokens.RefreshToken is { } rotated && rotated != stored.Refresh || !string.IsNullOrWhiteSpace(tokens.Scope) && tokens.Scope != stored.Scope && provider.HasWrite(tokens.Scope) != provider.HasWrite(stored.Scope))
                Write(provider, stored with { Refresh = tokens.RefreshToken ?? stored.Refresh, Scope = string.IsNullOrWhiteSpace(tokens.Scope) ? stored.Scope : tokens.Scope });
            lock (gate) { access[provider] = (tokens.AccessToken, tokens.ExpiresAt); if (needsReconnect.Remove(provider)) { Changed?.Invoke(); } }
            return tokens.AccessToken;
        }
        finally { mutex.Release(); }
    }

    /// <summary>Runs a call with an access token. A 401 gets one more try with a fresh token.</summary>
    public async Task<T> WithTokenAsync<T>(CloudProvider provider, Func<string, Task<T>> call, CancellationToken cancel = default)
    {
        var token = await AccessTokenAsync(provider, false, cancel).ConfigureAwait(false);
        try { return await call(token).ConfigureAwait(false); }
        catch (CloudCalendarException e) when (e.Kind == CloudFailure.SignIn)
        {
            token = await AccessTokenAsync(provider, true, cancel).ConfigureAwait(false);
            return await call(token).ConfigureAwait(false);
        }
    }
}
