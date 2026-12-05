using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Raised when the server rejects the removal command's own credential (HTTP 401). The credential is never refreshed implicitly.</summary>
public sealed class AccountRemovalAuthorizationRequired() : Exception("Sign in to this account again to finish removal. Your remaining device copies have been kept.");

/// <summary>
/// One durable account-removal command (Swift <c>AccountRemovalCommand</c>): the account, the server it belongs to, the bearer credential captured when
/// it was created and, after step one, the server's status proof. Keep it in a device vault between steps; a lost reply is retried with exactly
/// this authorization. The credential is redacted from <see cref="ToString"/>.
/// </summary>
public sealed class AccountRemovalCommand
{
    static readonly Regex ProofShape = new(@"^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);

    /// <summary>Command id, sent with the execution request.</summary>
    public string Id { get; }
    /// <summary>The account being removed (lower-case UUID).</summary>
    public string Account { get; }
    /// <summary>The account server origin (<c>https://host</c>, no path).</summary>
    public string Origin { get; }
    /// <summary>The bearer credential captured when the command was created.</summary>
    public string Authorization { get; }
    /// <summary>The server's proof from the prepare step.</summary>
    public string? StatusProof { get; private set; }
    /// <summary>True once the server confirmed deletion; local cleanup then needs no network.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>Creates a command and validates it (valid account and origin; a printable-ASCII credential of at most 8192 bytes).</summary>
    public AccountRemovalCommand(string account, string origin, string authorization, string? id = null)
    {
        Id = id ?? Rec.NewId(); Account = account; Origin = origin; Authorization = authorization;
        if (!Valid) throw new FeatureFailure("Account removal needs a valid signed-in workspace.");
    }

    /// <summary>Whether the command is well formed.</summary>
    public bool Valid
        => CloudText.CanonicalId(Account) && CloudText.CanonicalId(Id) && PlainOrigin(Origin) && Authorization.Length > 0 && Encoding.UTF8.GetByteCount(Authorization) <= 8192
           && Authorization.All(c => c is >= (char)33 and <= (char)126) && (StatusProof is null || ValidProof(StatusProof)) && (!Confirmed || StatusProof is not null);

    static bool PlainOrigin(string s)
        => Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.Length > 0 && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0
           && (u.AbsolutePath is "" or "/") && !s.Contains('?') && !s.Contains('#');

    /// <summary>A status proof: at most 2048 bytes, <c>{base64url}.{43 base64url characters}</c>.</summary>
    public static bool ValidProof(string value) => Encoding.UTF8.GetByteCount(value) <= 2048 && ProofShape.IsMatch(value);

    /// <summary>Stores the proof from step one; refused for a confirmed command or an invalid proof.</summary>
    public AccountRemovalCommand Prepared(string proof)
    {
        if (!Valid || Confirmed || !ValidProof(proof)) throw new OperationCanceledException();
        var copy = new AccountRemovalCommand(Account, Origin, Authorization, Id) { StatusProof = proof };
        return copy;
    }

    /// <summary>A copy marked as confirmed (the server deleted the account).</summary>
    public AccountRemovalCommand AsConfirmed()
        => StatusProof is null ? throw new OperationCanceledException() : new AccountRemovalCommand(Account, Origin, Authorization, Id) { StatusProof = StatusProof, Confirmed = true };

    /// <inheritdoc />
    public override string ToString() => "Account removal command (credential redacted)";
}

/// <summary>
/// The two-step account deletion against <c>POST /functions/v1/delete-account</c>. Step one sends <c>{"action":"prepare"}</c> and returns a status proof;
/// the caller saves it durably, then step two sends <c>{}</c> with the proof and command id. Both steps use the command's own bearer, never a
/// refreshed one, headers <c>X-Taskfold-Account-Removal: 2</c> and <c>Cache-Control: no-store</c>, a 25 s limit and answers of at most 4096 bytes.
/// Clearing local data after confirmation is the caller's job.
/// </summary>
public sealed class AccountRemovalClient(Backend backend, CloudTransport transport)
{
    /// <summary>Largest answer accepted.</summary>
    public const int MaximumBytes = 4096;
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(25);

    /// <summary>Captures the signed-in account and its access token as a new command (optionally after forcing a token refresh).</summary>
    public async Task<AccountRemovalCommand> CommandAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var session = await backend.GetFreshSessionAsync(ct).ConfigureAwait(false);
        if (forceRefresh) { await backend.ForceRefreshAsync(session.AccessToken, ct).ConfigureAwait(false); session = await backend.GetFreshSessionAsync(ct).ConfigureAwait(false); }
        return new AccountRemovalCommand(session.User.Id, ManagementCalls.BackendOrigin(backend), session.AccessToken);
    }

    /// <summary>Step one: asks the server to prepare removal. Nothing is deleted. Returns the status proof to save before step two.</summary>
    public async Task<string> PrepareAsync(AccountRemovalCommand command, CancellationToken ct = default)
    {
        var receipt = await SendAsync(command, preparing: true, ct).ConfigureAwait(false);
        if (receipt.Str("account") != command.Account || receipt.Str("proof") is not { } proof || !AccountRemovalCommand.ValidProof(proof) || !(receipt["prepared"] is JsonValue pv && pv.TryGetValue<bool>(out var ok) && ok))
            throw new FeatureFailure("The server did not confirm account removal preparation. Your local work has been kept.");
        return proof;
    }

    /// <summary>Step two: deletes the account. The answer must carry the JSON boolean <c>deleted: true</c>; anything else is "not confirmed".</summary>
    public async Task PerformAsync(AccountRemovalCommand command, CancellationToken ct = default)
    {
        if (!command.Valid || command.Origin != ManagementCalls.BackendOrigin(backend)) throw new FeatureFailure("Return to this account's original server to finish removal.");
        if (command.Confirmed) return;
        if (command.StatusProof is null) throw new FeatureFailure("Prepare account removal securely before continuing.");
        var receipt = await SendAsync(command, preparing: false, ct).ConfigureAwait(false);
        if (!(receipt["deleted"] is JsonValue v && v.TryGetValue<bool>(out var deleted) && deleted))
            throw new FeatureFailure("The server did not confirm account removal. Your local work is still on this device. Try again.");
    }

    async Task<JsonObject> SendAsync(AccountRemovalCommand command, bool preparing, CancellationToken ct)
    {
        if (!command.Valid || command.Origin != ManagementCalls.BackendOrigin(backend) || command.Confirmed) throw new OperationCanceledException();
        var headers = new Dictionary<string, string>(CloudWire.NoStore) { ["X-Taskfold-Account-Removal"] = "2" };
        if (!preparing)
        {
            headers["X-Taskfold-Account-Removal-Proof"] = command.StatusProof!;
            headers["X-Taskfold-Account-Removal-Command"] = command.Id;
        }
        CloudResponse response;
        try
        {
            response = await transport.SendAuthorizedAsync(HttpMethod.Post, command.Origin.TrimEnd('/') + "/functions/v1/delete-account",
                Encoding.UTF8.GetBytes(preparing ? """{"action":"prepare"}""" : "{}"), command.Authorization, headers, MaximumBytes, Limit, ct).ConfigureAwait(false);
        }
        catch (BackendException e) when (e.Message.Contains("larger than allowed", StringComparison.Ordinal)) { throw new FeatureFailure("The server did not confirm account removal. Try again."); }
        JsonObject? receipt = null;
        try { receipt = Rec.Parse(response.Text) as JsonObject; } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { }
        if (response.Status == 401) throw new AccountRemovalAuthorizationRequired();
        if (response.Status is < 200 or >= 300)
        {
            var text = receipt?.Str("error");
            throw new FeatureFailure(string.IsNullOrEmpty(text) ? "Account removal could not be confirmed. Some server data may already be removed. Try again." : text.Length > 500 ? text[..500] : text);
        }
        return receipt ?? new JsonObject();
    }
}
