using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Small validators shared by the automation, webhook and email clients.</summary>
public static class CloudText
{
    /// <summary>A lower-case hyphenated UUID (the Mac's <c>AutomationKey.canonicalID</c>).</summary>
    public static bool CanonicalId(string? value) => value is { Length: 36 } && Guid.TryParseExact(value, "D", out var g) && g.ToString("D") == value;

    /// <summary>The all-zero UUID.</summary>
    public const string NilId = "00000000-0000-0000-0000-000000000000";

    /// <summary>A canonical id that is not the all-zero one.</summary>
    public static bool RealId(string? value) => CanonicalId(value) && value != NilId;

    /// <summary>Number of Unicode scalars (not UTF-16 units).</summary>
    public static int Scalars(string s) => s.EnumerateRunes().Count();

    /// <summary>Whether any scalar is a control or format character (Foundation's <c>controlCharacters</c>: Cc and Cf).</summary>
    public static bool HasControl(string s) => s.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

    /// <summary>A display name for a key, connection or address: not blank, at most 80 scalars and 320 UTF-8 bytes, no control characters.</summary>
    public static bool Name(string s) => s.Trim().Length > 0 && Scalars(s) <= 80 && Encoding.UTF8.GetByteCount(s) <= 320 && !HasControl(s);

    /// <summary>A timestamp from a JSON node: a string of at most 40 characters containing "T" that parses as ISO 8601 with a zone.</summary>
    public static DateTimeOffset? Date(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 40 && s.Contains('T') && SharedWire.Instant(s) is { } i
            ? i.Second.AddTicks(Fraction(i.Fraction)) : null;

    static long Fraction(string digits)
        => digits.Length == 0 ? 0 : long.Parse(digits.PadRight(7, '0')[..7], CultureInfo.InvariantCulture);

    /// <summary>A non-negative integer count in a row, at most <paramref name="max"/>; throws <paramref name="invalid"/> otherwise.</summary>
    public static int Count(JsonObject row, string key, BackendException invalid, int max = int.MaxValue)
        => SharedWire.Integer(row[key]) is { } n && n <= max ? (int)n : throw invalid;

    /// <summary>Standard base64 turned URL-safe and unpadded.</summary>
    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Lower-case hex SHA-256 of a UTF-8 string.</summary>
    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// An account-server origin: <c>https://host[:port]</c> with no user, path, query or fragment. Returns the normalised origin
    /// (<c>scheme://host[:port]</c>, no trailing slash), or null.
    /// </summary>
    public static string? Origin(string? text)
    {
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.Host.Length == 0 || u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        var rest = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        if (rest.Contains('/') || rest.Contains('?') || rest.Contains('#') || rest.Contains('@')) return null;
        return u.GetLeftPart(UriPartial.Authority);
    }
}

/// <summary>The one origin-bound transport for the management edge functions (automation-keys, automation-webhooks, email-routes).</summary>
public static class ManagementCalls
{
    /// <summary>Largest answer these functions may send.</summary>
    public const int MaximumResponseBytes = 256_000;

    /// <summary>The configured account server as an origin, or throws when the configuration is not a plain https origin.</summary>
    public static string BackendOrigin(Backend backend)
        => CloudText.Origin(backend.Config.Url.TrimEnd('/')) ?? throw BackendException.Invalid("The account server configuration is unavailable.");

    /// <summary>
    /// <c>POST {path}</c> with <c>{"action":…, "body":…}</c> and <c>Cache-Control: no-store</c> plus <paramref name="extra"/> headers.
    /// Refused before any request unless the signed-in account is <paramref name="account"/> and the backend origin is <paramref name="origin"/>.
    /// The answer must be an object of at most <paramref name="limit"/> bytes whose <c>account</c> is this account.
    /// </summary>
    public static async Task<JsonObject> ReceiptAsync(Backend backend, string path, string action, JsonObject body, string account, string origin,
        IReadOnlyDictionary<string, string> extra, BackendException invalid, int limit = MaximumResponseBytes, CancellationToken ct = default, int? protocol = null)
    {
        if (backend.Session?.User.Id != account || !CloudText.CanonicalId(account) || origin != BackendOrigin(backend)) throw new OperationCanceledException("The account or server changed.");
        var headers = new Dictionary<string, string>(CloudWire.NoStore);
        foreach (var (k, v) in extra) headers[k] = v;
        var text = await backend.RequestAsync(HttpMethod.Post, path, new JsonObject { ["action"] = action, ["body"] = body.Clone() }, true, headers, ct).ConfigureAwait(false);
        if (Encoding.UTF8.GetByteCount(text) > limit) throw new BackendException(BackendErrorKind.Rejected, "The connection response is too large. Reload and try again.");
        JsonObject receipt;
        try { receipt = Rec.Parse(text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw invalid; }
        if (receipt.Str("account") != account || (protocol is { } p && SharedWire.Integer(receipt["protocol"]) != p)) throw invalid;
        return receipt;
    }
}

/// <summary>The five permissions an automation key can carry.</summary>
public enum AutomationScope { Read, Create, Update, Complete, Delete }

/// <summary>Wire names, titles and descriptions of <see cref="AutomationScope"/>.</summary>
public static class AutomationScopes
{
    /// <summary>The wire string, e.g. <c>tasks:read</c>.</summary>
    public static string Wire(AutomationScope s) => s switch
    {
        AutomationScope.Read => "tasks:read", AutomationScope.Create => "tasks:create", AutomationScope.Update => "tasks:update",
        AutomationScope.Complete => "tasks:complete", _ => "tasks:delete",
    };

    /// <summary>Parses a wire string; null when unknown.</summary>
    public static AutomationScope? Parse(string? s) => Enum.GetValues<AutomationScope>().Select(x => (AutomationScope?)x).FirstOrDefault(x => Wire(x!.Value) == s);

    /// <summary>All five scopes, in the Mac's order.</summary>
    public static IReadOnlyList<AutomationScope> All => Enum.GetValues<AutomationScope>();

    /// <summary>Short title shown beside the toggle.</summary>
    public static string Title(AutomationScope s) => s switch
    {
        AutomationScope.Read => "Read tasks", AutomationScope.Create => "Create tasks", AutomationScope.Update => "Edit task details and checklists",
        AutomationScope.Complete => "Complete and reopen tasks", _ => "Delete tasks",
    };

    /// <summary>One-line explanation of what the scope allows.</summary>
    public static string Detail(AutomationScope s) => s switch
    {
        AutomationScope.Read => "Read this account’s Inbox, accessible tasks, and project and section names.",
        AutomationScope.Create => "Add tasks to Inbox and active projects you can access.",
        AutomationScope.Update => "Change task details, planning, portable reminders, labels, assignments and checklist structure.",
        AutomationScope.Complete => "Change task and checklist progress, including recurring tasks.",
        _ => "Remove tasks and linked occurrences included in a current deletion review.",
    };
}

/// <summary>
/// An enrollment in progress: the key id, its settings and a secret generated on this device. Only the SHA-256 of the secret is ever sent.
/// The secret (<c>tfk_v1_{id without hyphens}_{43 base64url characters}</c>) is shown once and is redacted from <see cref="ToString"/>.
/// </summary>
public sealed class AutomationKeyDraft
{
    /// <summary>Allowed lifetimes in days.</summary>
    public static readonly IReadOnlyList<int> AllowedDays = [7, 30, 90, 365];

    /// <summary>Key id (lower-case UUID).</summary>
    public string Id { get; }
    /// <summary>Owning account.</summary>
    public string Account { get; }
    /// <summary>Account server origin.</summary>
    public string Origin { get; }
    /// <summary>Trimmed display name.</summary>
    public string Name { get; }
    /// <summary>Scopes, sorted by wire name.</summary>
    public IReadOnlyList<AutomationScope> Scopes { get; }
    /// <summary>Lifetime in days.</summary>
    public int Days { get; }
    readonly string _secret;

    /// <summary>Validates the settings (nothing is drawn from <paramref name="entropy"/> until they are valid) and builds the draft.</summary>
    public AutomationKeyDraft(string account, string origin, string name, IEnumerable<AutomationScope> scopes, int days, string? id = null, Func<byte[]>? entropy = null)
    {
        var normalizedOrigin = CloudText.Origin(origin);
        if (!CloudText.CanonicalId(account) || normalizedOrigin is null) throw BackendException.Invalid("Sign in to your account before creating an automation key.");
        name = name.Trim();
        var set = scopes.Distinct().ToList();
        id ??= Rec.NewId();
        if (id == CloudText.NilId || !CloudText.CanonicalId(id) || name.Length == 0 || CloudText.Scalars(name) > 80 || Encoding.UTF8.GetByteCount(name) > 320 || CloudText.HasControl(name)
            || set.Count == 0 || !AllowedDays.Contains(days)) throw BackendException.Invalid("Choose a name, permissions and expiry for this key.");
        var bytes = (entropy ?? (() => RandomNumberGenerator.GetBytes(32)))();
        if (bytes.Length != 32) throw BackendException.Invalid("A secure key could not be created. Try again.");
        Id = id; Account = account; Origin = normalizedOrigin; Name = name; Days = days;
        Scopes = set.OrderBy(s => AutomationScopes.Wire(s), StringComparer.Ordinal).ToList();
        _secret = "tfk_v1_" + id.Replace("-", "") + "_" + CloudText.Base64Url(bytes);
    }

    /// <summary>The secret, for the one-time review screen only.</summary>
    public string SecretForOneTimeReview => _secret;

    /// <summary>The <c>create</c> body: <c>{id, name, token_hash, scopes, ttl_days}</c>. The secret itself is never included.</summary>
    public JsonObject Body() => new()
    {
        ["id"] = Id, ["name"] = Name, ["token_hash"] = CloudText.Sha256Hex(_secret),
        ["scopes"] = Rec.ArrayOf(Scopes.Select(AutomationScopes.Wire)), ["ttl_days"] = Days,
    };

    /// <inheritdoc />
    public override string ToString() => "Automation key draft (secret redacted)";
}

/// <summary>A key as the server lists it (never including the secret).</summary>
public sealed record AutomationKey(string Id, string Name, string Prefix, IReadOnlyList<AutomationScope> Scopes, DateTimeOffset Created, DateTimeOffset Expires, DateTimeOffset? Revoked, DateTimeOffset? LastUsed)
{
    internal static BackendException Invalid => BackendException.Invalid("Automation access was not confirmed. Reload your keys and try again.");

    /// <summary>Active: not revoked and not yet expired at <paramref name="at"/>.</summary>
    public bool Active(DateTimeOffset at) => Revoked is null && Expires > at;

    /// <summary>Validates a server row (id, name, <c>tfk_v1_</c> prefix of the id, 1..5 distinct known scopes, dates) and parses it.</summary>
    public static AutomationKey Parse(JsonObject row)
    {
        var id = row.StrOr("id"); var name = row.StrOr("name"); var prefix = row.StrOr("prefix");
        var raw = row.Arr("scopes")?.ToList() ?? [];
        var scopes = raw.Select(n => AutomationScopes.Parse((n as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null)).Where(s => s is not null).Select(s => s!.Value).ToList();
        if (!CloudText.CanonicalId(id) || name.Trim().Length == 0 || CloudText.Scalars(name) > 80 || Encoding.UTF8.GetByteCount(name) > 320 || CloudText.HasControl(name)
            || prefix != "tfk_v1_" + id.Replace("-", "")[..8] || scopes.Count is 0 or > 5 || scopes.Count != raw.Count || scopes.Distinct().Count() != scopes.Count
            || CloudText.Date(row["created_at"]) is not { } created || CloudText.Date(row["expires_at"]) is not { } expires
            || !(row.IsNull("revoked_at") && row.ContainsKey("revoked_at") || CloudText.Date(row["revoked_at"]) is not null)
            || !(row.IsNull("last_used_at") && row.ContainsKey("last_used_at") || CloudText.Date(row["last_used_at"]) is not null)) throw Invalid;
        return new AutomationKey(id, name, prefix, scopes, created, expires, CloudText.Date(row["revoked_at"]), CloudText.Date(row["last_used_at"]));
    }
}

/// <summary>One page of keys and the cursor for the next.</summary>
public sealed record AutomationKeyPage(IReadOnlyList<AutomationKey> Keys, string? NextCursor)
{
    /// <summary>Largest page.</summary>
    public const int Size = 50;

    /// <summary>Validates <c>{account, keys:[…≤100], next_cursor}</c>: same account, distinct ids, cursor null or the last key's id.</summary>
    public static AutomationKeyPage Parse(JsonObject receipt, string account)
    {
        if (!CloudText.CanonicalId(account) || receipt.Str("account") != account || receipt.Arr("keys") is not { Count: <= 100 } rows) throw AutomationKey.Invalid;
        var keys = rows.Select(r => r is JsonObject o ? AutomationKey.Parse(o) : throw AutomationKey.Invalid).ToList();
        var cursor = receipt["next_cursor"];
        var ok = keys.Select(k => k.Id).Distinct().Count() == keys.Count
            && (receipt.IsNull("next_cursor") && receipt.ContainsKey("next_cursor") || (cursor is JsonValue v && v.TryGetValue<string>(out var c) && c == keys.LastOrDefault()?.Id && CloudText.CanonicalId(c)));
        if (!ok) throw AutomationKey.Invalid;
        return new AutomationKeyPage(keys, receipt.IsNull("next_cursor") ? null : receipt.Str("next_cursor"));
    }
}

/// <summary>
/// The <c>automation-keys</c> edge function: list, create, revoke and cancel API keys. Every call is
/// <c>POST /functions/v1/automation-keys {"action","body"}</c> with <c>X-Taskfold-Automation: 1</c> and <c>Cache-Control: no-store</c>.
/// </summary>
public sealed class AutomationClient(Backend backend, TimeProvider? time = null)
{
    const string Path = "/functions/v1/automation-keys";
    static readonly IReadOnlyDictionary<string, string> Marker = new Dictionary<string, string> { ["X-Taskfold-Automation"] = "1" };
    readonly TimeProvider _time = time ?? backend.Time;

    Task<JsonObject> Call(string action, JsonObject body, string account, string origin, CancellationToken ct)
        => ManagementCalls.ReceiptAsync(backend, Path, action, body, account, origin, Marker, AutomationKey.Invalid, ct: ct);

    /// <summary>The list body: <c>{limit:50, include_inactive, cursor?}</c>.</summary>
    public static JsonObject ListBody(string? cursor, bool includeInactive)
    {
        var body = new JsonObject { ["limit"] = AutomationKeyPage.Size, ["include_inactive"] = includeInactive };
        if (cursor is not null) body["cursor"] = CloudText.CanonicalId(cursor) ? cursor : throw AutomationKey.Invalid;
        return body;
    }

    /// <summary>Lists keys (active only unless <paramref name="includeInactive"/>), 50 per page.</summary>
    public async Task<AutomationKeyPage> ListAsync(string account, string origin, string? cursor = null, bool includeInactive = false, CancellationToken ct = default)
        => AutomationKeyPage.Parse(await Call("list", ListBody(cursor, includeInactive), account, origin, ct).ConfigureAwait(false), account);

    /// <summary>Registers a key and verifies the server's row matches the draft (id, name, scopes, lifetime) and is active.</summary>
    public async Task<AutomationKey> RegisterAsync(AutomationKeyDraft draft, CancellationToken ct = default)
    {
        var receipt = await Call("create", draft.Body(), draft.Account, draft.Origin, ct).ConfigureAwait(false);
        var key = AutomationKey.Parse(receipt.Obj("key") ?? throw AutomationKey.Invalid);
        if (key.Id != draft.Id || key.Name != draft.Name || !key.Scopes.ToHashSet().SetEquals(draft.Scopes) || Math.Abs((key.Expires - key.Created).TotalSeconds - draft.Days * 86400.0) >= 0.01) throw AutomationKey.Invalid;
        if (!key.Active(_time.GetUtcNow())) throw BackendException.Invalid("This key is no longer active. Reload your keys and create a new one.");
        return key;
    }

    /// <summary>Revokes a key; the answer must be that key, revoked.</summary>
    public async Task<AutomationKey> RevokeAsync(string id, string account, string origin, CancellationToken ct = default)
    {
        if (!CloudText.CanonicalId(id)) throw AutomationKey.Invalid;
        var receipt = await Call("revoke", new JsonObject { ["id"] = id }, account, origin, ct).ConfigureAwait(false);
        var key = AutomationKey.Parse(receipt.Obj("key") ?? throw AutomationKey.Invalid);
        return key.Id == id && key.Revoked is not null ? key : throw AutomationKey.Invalid;
    }

    /// <summary>Cancels a key setup that never completed; the answer must be <c>{id, cancelled:true}</c>.</summary>
    public async Task CancelAsync(string id, string account, string origin, CancellationToken ct = default)
    {
        if (!CloudText.CanonicalId(id)) throw AutomationKey.Invalid;
        var receipt = await Call("cancel", new JsonObject { ["id"] = id }, account, origin, ct).ConfigureAwait(false);
        if (receipt.Str("id") != id || !(receipt["cancelled"] is JsonValue v && v.TryGetValue<bool>(out var b) && b)) throw AutomationKey.Invalid;
    }
}
