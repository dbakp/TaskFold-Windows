using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Validators and the alias hash for email capture (the Mac's <c>EmailCaptureValue</c>).</summary>
public static class EmailCaptureRules
{
    /// <summary>Error for any unconfirmed email-capture answer.</summary>
    public static BackendException Invalid => BackendException.Invalid("Email setup was not confirmed. Refresh its status before continuing.");

    static readonly Regex Tld = new("^[a-z]{2,63}$", RegexOptions.CultureInvariant);
    static readonly Regex Label = new("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
    static readonly Regex Sender = new(@"^[^\s@]+@[^\s@]+$", RegexOptions.CultureInvariant);

    /// <summary>A real (non-nil) canonical UUID.</summary>
    public static bool Id(string? v) => CloudText.RealId(v);

    /// <summary>A lower-case domain of at least two labels, at most 189 bytes, with an alphabetic top-level label.</summary>
    public static bool Domain(string v)
    {
        if (v.Length > 189 || v != v.ToLowerInvariant()) return false;
        var labels = v.Split('.');
        return labels.Length >= 2 && Tld.IsMatch(labels[^1]) && labels.All(l => Label.IsMatch(l));
    }

    /// <summary>A sender address: at most 254 bytes, one non-space local part and domain.</summary>
    public static bool SenderEmail(string v) => System.Text.Encoding.UTF8.GetByteCount(v) <= 254 && Sender.IsMatch(v);

    /// <summary>SHA-256 hex of the exact UTF-8 string <c>["taskfold-email-alias",1,"{address}"]</c> (the cross-runtime contract).</summary>
    public static string Hash(string address) => CloudText.Sha256Hex("[\"taskfold-email-alias\",1,\"" + address + "\"]");
}

/// <summary>
/// A capture address being created. The 64-hex local part is the capability: it never leaves the device in clear (only its hash is sent) and
/// is redacted from <see cref="ToString"/>.
/// </summary>
public sealed class EmailAddressDraft
{
    /// <summary>Route id.</summary>
    public string Id { get; }
    /// <summary>Owning account.</summary>
    public string Account { get; }
    /// <summary>Account server origin.</summary>
    public string Origin { get; }
    /// <summary>Capture domain.</summary>
    public string Domain { get; }
    /// <summary>Name.</summary>
    public string Name { get; }
    /// <summary>Destination project, or null for the Inbox.</summary>
    public string? Project { get; }
    /// <summary>The request time (ISO 8601 with milliseconds, UTC).</summary>
    public string RequestedAt { get; }
    readonly string _local;

    /// <summary>Validates and builds the draft. The Mac stamps <c>requested_at</c> as an internet date-time with fractional seconds.</summary>
    public EmailAddressDraft(string account, string origin, string domain, string name, string? project, DateTimeOffset now, string? id = null, Func<byte[]>? entropy = null)
    {
        id ??= Rec.NewId();
        if (!EmailCaptureRules.Id(account) || !EmailCaptureRules.Id(id) || !WebhookRules.Origin(origin) || !EmailCaptureRules.Domain(domain) || !WebhookRules.Name(name)
            || (project is not null && !EmailCaptureRules.Id(project))) throw EmailCaptureRules.Invalid;
        var bytes = (entropy ?? (() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))();
        if (bytes.Length != 32) throw EmailCaptureRules.Invalid;
        Id = id; Account = account; Origin = origin; Domain = domain; Name = name; Project = project;
        _local = Convert.ToHexString(bytes).ToLowerInvariant();
        RequestedAt = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The full capture address (<c>{64 hex}@{domain}</c>).</summary>
    public string Address => _local + "@" + Domain;
    /// <summary>The alias hash sent to the server.</summary>
    public string Hash => EmailCaptureRules.Hash(Address);

    /// <summary>The create body: <c>{id, name, domain, project_id, alias_hash, requested_at}</c>.</summary>
    public JsonObject Body() => new() { ["id"] = Id, ["name"] = Name, ["domain"] = Domain, ["project_id"] = Project, ["alias_hash"] = Hash, ["requested_at"] = RequestedAt };

    /// <inheritdoc />
    public override string ToString() => "Email address setup (private address redacted)";
}

/// <summary>A capture route as the server lists it.</summary>
public sealed record EmailRoute(string Id, string Name, string Sender, string State, string? Project, string? RotatedTo, string? Domain, int Revision)
{
    /// <summary>Validates and parses a route row.</summary>
    public static EmailRoute Parse(JsonObject row)
    {
        var bad = EmailCaptureRules.Invalid;
        string id = row.StrOr("id"), name = row.StrOr("name"), sender = row.StrOr("sender_email"), state = row.StrOr("state");
        if (!EmailCaptureRules.Id(id) || !WebhookRules.Name(name) || !EmailCaptureRules.SenderEmail(sender) || state is not ("active" or "paused" or "revoked")) throw bad;
        foreach (var k in new[] { "created_at", "updated_at", "accept_after" }) if (CloudText.Date(row[k]) is null) throw bad;
        string? Optional(string key)
        {
            if (row.ContainsKey(key) && row.IsNull(key)) return null;
            var v = row.StrOr(key);
            return EmailCaptureRules.Id(v) ? v : throw bad;
        }
        var revision = CloudText.Count(row, "revision", bad);
        if (revision <= 0) throw bad;
        string? domain;
        if (row.ContainsKey("alias_domain") && row.IsNull("alias_domain") && state == "revoked") domain = null;
        else { domain = row.StrOr("alias_domain"); if (!EmailCaptureRules.Domain(domain)) throw bad; }
        return new EmailRoute(id, name, sender, state, Optional("project_id"), Optional("rotated_to"), domain, revision);
    }
}

/// <summary>One change to a capture address: create, pause, resume, revoke or rotate.</summary>
public sealed class EmailAddressOperation
{
    /// <summary>The action name.</summary>
    public string Action { get; }
    /// <summary>The route id the action targets.</summary>
    public string Id { get; }
    /// <summary>Server revision this action is based on (0 for create).</summary>
    public int Revision { get; }
    /// <summary>The capture domain header value, when the action carries one.</summary>
    public string? Domain { get; }
    /// <summary>The new address (create and rotate).</summary>
    public EmailAddressDraft? Draft { get; }

    /// <summary>Validates the combination of fields exactly as the Mac does.</summary>
    public EmailAddressOperation(string action, string id, int revision = 0, string? domain = null, EmailAddressDraft? draft = null)
    {
        if (action is not ("create" or "pause" or "resume" or "revoke" or "rotate") || !EmailCaptureRules.Id(id) || revision < 0 || revision > 2147483646 || (domain is not null && !EmailCaptureRules.Domain(domain))) throw EmailCaptureRules.Invalid;
        if (action == "create") { if (draft?.Id != id || domain != draft.Domain || revision != 0) throw EmailCaptureRules.Invalid; }
        else if (action == "rotate") { if (draft is null || draft.Id == id || draft.Domain != domain || revision <= 0) throw EmailCaptureRules.Invalid; }
        else if (draft is not null || !(action == "revoke" || revision > 0) || (action == "resume" && domain is null)) throw EmailCaptureRules.Invalid;
        Action = action; Id = id; Revision = revision; Domain = domain; Draft = draft;
    }

    /// <summary>The request body for this action.</summary>
    public JsonObject Body()
    {
        if (Action == "create") return Draft!.Body();
        var b = new JsonObject { ["id"] = Id, ["revision"] = Revision };
        if (Action == "rotate") b["replacement"] = Draft!.Body();
        if (Action == "resume") b["domain"] = Domain;
        return b;
    }
}

/// <summary>The result of listing routes: whether capture is available, the capture domain and the routes.</summary>
public sealed record EmailRouteList(bool Available, string? Domain, IReadOnlyList<EmailRoute> Routes);

/// <summary>
/// The <c>email-routes</c> edge function: <c>POST /functions/v1/email-routes {"action","body"}</c> with <c>X-Taskfold-Email: 2</c>, optional
/// <c>X-Taskfold-Email-Domain</c> and <c>Cache-Control: no-store</c>. Every answer must carry <c>protocol: 2</c> and this account.
/// </summary>
public sealed class EmailCaptureClient(Backend backend)
{
    const string Path = "/functions/v1/email-routes";

    Task<JsonObject> Call(string action, JsonObject body, string? domain, string account, string origin, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["X-Taskfold-Email"] = "2" };
        if (domain is not null) headers["X-Taskfold-Email-Domain"] = EmailCaptureRules.Domain(domain) ? domain : throw EmailCaptureRules.Invalid;
        return ManagementCalls.ReceiptAsync(backend, Path, action, body, account, origin, headers, EmailCaptureRules.Invalid, ct: ct, protocol: 2);
    }

    /// <summary>Lists routes: body <c>{}</c>. At most 512 routes, distinct ids, and <c>available</c> must equal "a domain is present".</summary>
    public async Task<EmailRouteList> ListAsync(string account, string origin, CancellationToken ct = default)
    {
        var r = await Call("list", new JsonObject(), null, account, origin, ct).ConfigureAwait(false);
        if (r["available"] is not JsonValue av || !av.TryGetValue<bool>(out var enabled) || r.Arr("routes") is not { Count: <= 512 } rows) throw EmailCaptureRules.Invalid;
        var list = rows.Select(n => n is JsonObject o ? EmailRoute.Parse(o) : throw EmailCaptureRules.Invalid).ToList();
        if (list.Select(x => x.Id).Distinct().Count() != list.Count) throw EmailCaptureRules.Invalid;
        string? domain = null;
        if (!(r.ContainsKey("domain") && r.IsNull("domain"))) { domain = r.StrOr("domain"); if (!EmailCaptureRules.Domain(domain)) throw EmailCaptureRules.Invalid; }
        if (enabled != (domain is not null)) throw EmailCaptureRules.Invalid;
        return new EmailRouteList(enabled, domain, list);
    }

    /// <summary>
    /// Sends one operation and validates the answer: a cancelled setup (<c>revoke</c> at revision 0), or a <c>route</c> with the right id, the draft's
    /// name/project/domain, the resulting state, and for rotate a <c>replaced</c> route that is revoked and points at the new one.
    /// Returns the new route (null when a setup was cancelled).
    /// </summary>
    public async Task<EmailRoute?> ApplyAsync(EmailAddressOperation op, string account, string origin, CancellationToken ct = default)
    {
        var r = await Call(op.Action, op.Body(), op.Domain, account, origin, ct).ConfigureAwait(false);
        if (r["cancelled"] is JsonValue c && c.TryGetValue<bool>(out var cancelled) && cancelled)
            return op.Action == "revoke" && op.Revision == 0 && r.Str("id") == op.Id ? null : throw EmailCaptureRules.Invalid;
        var row = EmailRoute.Parse(r.Obj("route") ?? throw EmailCaptureRules.Invalid);
        if (row.Id != (op.Draft?.Id ?? op.Id)) throw EmailCaptureRules.Invalid;
        if (op.Draft is { } d && (row.Name != d.Name || row.Project != d.Project || row.Domain != d.Domain)) throw EmailCaptureRules.Invalid;
        if (op.Action == "rotate")
        {
            var old = EmailRoute.Parse(r.Obj("replaced") ?? throw EmailCaptureRules.Invalid);
            if (old.Id != op.Id || old.State != "revoked" || old.RotatedTo != row.Id) throw EmailCaptureRules.Invalid;
        }
        var wanted = op.Action switch { "pause" => "paused", "resume" => "active", "revoke" => "revoked", _ => null };
        return wanted is null || row.State == wanted ? row : throw EmailCaptureRules.Invalid;
    }
}
