using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The five task events a webhook can subscribe to.</summary>
public enum WebhookEvent { Created, Updated, Completed, Reopened, Deleted }

/// <summary>Wire names and titles of <see cref="WebhookEvent"/>.</summary>
public static class WebhookEvents
{
    /// <summary>The wire string, e.g. <c>task.created</c>.</summary>
    public static string Wire(WebhookEvent e) => e switch
    {
        WebhookEvent.Created => "task.created", WebhookEvent.Updated => "task.updated", WebhookEvent.Completed => "task.completed",
        WebhookEvent.Reopened => "task.reopened", _ => "task.deleted",
    };

    /// <summary>Parses a wire string; null when unknown.</summary>
    public static WebhookEvent? Parse(string? s) => Enum.GetValues<WebhookEvent>().Select(x => (WebhookEvent?)x).FirstOrDefault(x => Wire(x!.Value) == s);

    /// <summary>Title shown in the picker.</summary>
    public static string Title(WebhookEvent e) => e switch
    {
        WebhookEvent.Created => "Created", WebhookEvent.Updated => "Edited or moved", WebhookEvent.Completed => "Completed",
        WebhookEvent.Reopened => "Reopened", _ => "Deleted",
    };
}

/// <summary>Validators for webhook settings and server answers (the Mac's <c>WebhookValue</c>).</summary>
public static class WebhookRules
{
    /// <summary>Error text for any unconfirmed webhook answer.</summary>
    public static BackendException Invalid => BackendException.Invalid("The connection was not confirmed. Reload and review its settings before trying again.");

    /// <summary>Error codes a delivery or event may report.</summary>
    public static readonly IReadOnlySet<string> Errors = new HashSet<string>
        { "quota", "configuration", "refused", "gone", "temporary", "expired", "attempts_exhausted", "connection_unavailable", "resource_unavailable", "account_unavailable" };

    /// <summary>Name: already trimmed, not empty, at most 80 scalars and 320 bytes, no control characters.</summary>
    public static bool Name(string s) => s == s.Trim() && CloudText.Name(s);

    /// <summary>A receiver origin: <c>https://host[:port]</c> only.</summary>
    public static bool Origin(string s) => CloudText.Origin(s) is not null;

    /// <summary>An endpoint: https, at most 2048 bytes, no whitespace or control characters, no credentials or fragment, port absent or 443.</summary>
    public static bool Endpoint(string s)
    {
        if (Encoding.UTF8.GetByteCount(s) > 2048 || s.EnumerateRunes().Any(r => System.Text.Rune.IsWhiteSpace(r) || System.Text.Rune.IsControl(r) || System.Globalization.CharUnicodeInfo.GetUnicodeCategory(r.Value) == System.Globalization.UnicodeCategory.Format)) return false;
        if (s.Contains('#') || !Uri.TryCreate(s, UriKind.Absolute, out var u)) return false;
        return u.Scheme == Uri.UriSchemeHttps && u.Host.Length > 0 && u.UserInfo.Length == 0 && u.Port == 443;
    }

    /// <summary>Whether two https URLs name the same receiver host (case-insensitive, IPv6 by value) and port.</summary>
    public static bool SameReceiverOrigin(string origin, string endpoint)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var a) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var b)
            || a.Scheme != Uri.UriSchemeHttps || b.Scheme != Uri.UriSchemeHttps || a.Port != b.Port) return false;
        var x = a.Host.ToLowerInvariant(); var y = b.Host.ToLowerInvariant();
        if (x == y) return true;
        return IPAddress.TryParse(x.Trim('[', ']'), out var ix) && IPAddress.TryParse(y.Trim('[', ']'), out var iy)
            && ix.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && iy.AddressFamily == ix.AddressFamily && ix.Equals(iy);
    }
}

/// <summary>
/// A webhook being set up. The secret (<c>tfwh_v1_</c> plus 43 base64url characters) is sent to the server in <see cref="Body"/>, because the
/// server signs deliveries with it, and is redacted from <see cref="ToString"/>.
/// </summary>
public sealed class WebhookDraft
{
    /// <summary>Allowed lifetimes in days.</summary>
    public static readonly IReadOnlyList<int> AllowedDays = [30, 90, 365];

    /// <summary>Connection id (lower-case UUID).</summary>
    public string Id { get; }
    /// <summary>Owning account.</summary>
    public string Account { get; }
    /// <summary>Account server origin.</summary>
    public string Origin { get; }
    /// <summary>Name.</summary>
    public string Name { get; }
    /// <summary>Receiver URL.</summary>
    public string Endpoint { get; }
    /// <summary><c>all</c>, <c>inbox</c> or <c>project</c>.</summary>
    public string Scope { get; }
    /// <summary>Project id when <see cref="Scope"/> is <c>project</c>.</summary>
    public string? Project { get; }
    /// <summary>Subscribed events sorted by wire name.</summary>
    public IReadOnlyList<WebhookEvent> Events { get; }
    /// <summary>Lifetime in days.</summary>
    public int Days { get; }
    /// <summary>The signing secret.</summary>
    public string Secret { get; }

    /// <summary>Validates and builds the draft; throws <see cref="WebhookRules.Invalid"/>-style errors on bad settings.</summary>
    public WebhookDraft(string account, string origin, string name, string endpoint, string scope, string? project, IEnumerable<WebhookEvent> events, int days, string? id = null, Func<byte[]>? entropy = null)
    {
        var set = events.Distinct().ToList();
        id ??= Rec.NewId();
        if (!CloudText.CanonicalId(account) || !CloudText.RealId(id) || !WebhookRules.Origin(origin) || !WebhookRules.Name(name) || !WebhookRules.Endpoint(endpoint)
            || scope is not ("all" or "inbox" or "project") || (scope == "project" ? !CloudText.RealId(project) : project is not null)
            || set.Count == 0 || !AllowedDays.Contains(days)) throw WebhookRules.Invalid;
        var bytes = (entropy ?? (() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))();
        if (bytes.Length != 32) throw WebhookRules.Invalid;
        Id = id; Account = account; Origin = origin; Name = name; Endpoint = endpoint; Scope = scope; Project = project; Days = days;
        Events = set.OrderBy(WebhookEvents.Wire, StringComparer.Ordinal).ToList();
        Secret = "tfwh_v1_" + CloudText.Base64Url(bytes);
    }

    /// <summary>The <c>create</c> body.</summary>
    public JsonObject Body() => new()
    {
        ["id"] = Id, ["name"] = Name, ["endpoint"] = Endpoint, ["scope"] = Scope, ["project_id"] = Project,
        ["events"] = Rec.ArrayOf(Events.Select(WebhookEvents.Wire)), ["ttl_days"] = Days, ["secret"] = Secret,
    };

    /// <inheritdoc />
    public override string ToString() => "Webhook setup (private configuration redacted)";
}

/// <summary>Delivery health summary of a connection.</summary>
public sealed record WebhookDelivery(int Pending, int RetainedBytes, int Missed, int Delivered, int Failed, string? CaptureIssue, string? Blocked, string? Error)
{
    /// <summary>Validates and parses a <c>delivery</c> object (<c>version</c> must be 1).</summary>
    public static WebhookDelivery Parse(JsonObject row)
    {
        var bad = WebhookRules.Invalid;
        if (SharedWire.Integer(row["version"]) != 1) throw bad;
        string? Choice(string key, IEnumerable<string> allowed)
        {
            if (row.ContainsKey(key) && row.IsNull(key)) return null;
            var v = row.StrOr(key);
            return allowed.Contains(v) ? v : throw bad;
        }
        var capture = Choice("capture_issue", ["event_quota", "queue_capacity", "payload_too_large"]);
        var blocked = Choice("blocked_reason", ["configuration", "refused", "gone"]);
        var error = Choice("last_error", WebhookRules.Errors);
        foreach (var k in new[] { "missed_since", "missed_until", "last_success", "last_failure" })
            if (!(row.ContainsKey(k) && row.IsNull(k)) && CloudText.Date(row[k]) is null) throw bad;
        return new WebhookDelivery(CloudText.Count(row, "pending", bad, 256), CloudText.Count(row, "retained_bytes", bad, 33_554_432), CloudText.Count(row, "missed", bad),
            CloudText.Count(row, "delivered", bad), CloudText.Count(row, "failed", bad), capture, blocked, error);
    }

    /// <summary>Plain-language recovery advice, or null.</summary>
    public string? Recovery
    {
        get
        {
            if (Missed > 0) return $"{Missed} changes weren’t queued. Refresh your tool’s copy of these tasks from Taskfold before relying on it again. This count is cumulative. Resuming won’t replay missing changes.";
            switch (Blocked)
            {
                case "gone": return "The receiver is no longer available. Check it before resuming. Failed deliveries need a separate Retry.";
                case "refused": return "The receiver refused delivery. Check its settings and permissions before resuming.";
                case "configuration": return "Delivery is waiting for a secure server configuration. Contact the service administrator; your tasks remain saved.";
            }
            return Error == "quota" ? "Delivery is waiting for its sending allowance to reset. Queued changes expire after 24 hours." : null;
        }
    }
}

/// <summary>A webhook connection as the server lists it.</summary>
public sealed record WebhookConnection(string Id, string Revision, string Name, string Origin, string Scope, string State, string? Project,
    IReadOnlyList<WebhookEvent> Events, DateTimeOffset Created, DateTimeOffset Expires, WebhookDelivery Delivery)
{
    /// <summary>Not expired or revoked at <paramref name="at"/>.</summary>
    public bool Usable(DateTimeOffset at) => State is not ("expired" or "revoked") && Expires > at;

    /// <summary>Validates and parses a connection row.</summary>
    public static WebhookConnection Parse(JsonObject row)
    {
        var bad = WebhookRules.Invalid;
        string id = row.StrOr("id"), revision = row.StrOr("revision"), name = row.StrOr("name"), origin = row.StrOr("origin"), scope = row.StrOr("scope"), state = row.StrOr("state");
        var raw = row.Arr("events")?.ToList() ?? [];
        var events = raw.Select(n => WebhookEvents.Parse((n as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null)).Where(e => e is not null).Select(e => e!.Value).ToList();
        if (!CloudText.CanonicalId(id) || !CloudText.CanonicalId(revision) || !WebhookRules.Name(name) || !WebhookRules.Origin(origin) || scope is not ("all" or "inbox" or "project")
            || state is not ("pending" or "active" or "paused" or "revoked" or "expired") || events.Count == 0 || events.Count != raw.Count || events.Distinct().Count() != events.Count
            || (scope == "project" ? !CloudText.CanonicalId(row.StrOr("project_id")) : !(row.ContainsKey("project_id") && row.IsNull("project_id")))
            || CloudText.Date(row["created_at"]) is not { } created || CloudText.Date(row["expires_at"]) is not { } expires || expires <= created
            || row.Obj("delivery") is not { } delivery) throw bad;
        foreach (var k in new[] { "verified_at", "revoked_at" })
            if (!(row.ContainsKey(k) && row.IsNull(k)) && CloudText.Date(row[k]) is null) throw bad;
        return new WebhookConnection(id, revision, name, origin, scope, state, scope == "project" ? row.Str("project_id") : null, events, created, expires, WebhookDelivery.Parse(delivery));
    }
}

/// <summary>One queued or finished delivery in a connection's history.</summary>
public sealed record WebhookHistoryEvent(string Id, string Type, string Status, string TaskId, string Generation, int Parts, int PartsDelivered, int Attempts, int ManualRetries,
    DateTimeOffset Created, DateTimeOffset Expires, string? Error)
{
    /// <summary>Failed, unexpired and with fewer than 3 manual retries.</summary>
    public bool Retryable(DateTimeOffset at) => Status == "failed" && Expires > at && ManualRetries < 3;

    /// <summary>Validates and parses a history event row.</summary>
    public static WebhookHistoryEvent Parse(JsonObject row)
    {
        var bad = WebhookRules.Invalid;
        string id = row.StrOr("id"), type = row.StrOr("type"), status = row.StrOr("status"), task = row.StrOr("task_id"), gen = row.StrOr("task_generation");
        if (!new[] { id, task, gen }.All(CloudText.CanonicalId) || !(WebhookEvents.Parse(type) is not null || type == "task.removed")
            || status is not ("pending" or "leased" or "failed" or "delivered" or "cancelled" or "expired")
            || CloudText.Date(row["created_at"]) is not { } created || CloudText.Date(row["expires_at"]) is not { } expires || CloudText.Date(row["next_attempt_at"]) is null
            || !(row.ContainsKey("finished_at") && row.IsNull("finished_at") || CloudText.Date(row["finished_at"]) is not null)
            || !(row.ContainsKey("error") && row.IsNull("error") || WebhookRules.Errors.Contains(row.StrOr("error")))) throw bad;
        var parts = CloudText.Count(row, "parts", bad, 94); var delivered = CloudText.Count(row, "parts_delivered", bad, parts);
        var attempts = CloudText.Count(row, "attempts", bad); var retries = CloudText.Count(row, "manual_retries", bad, 3);
        if (parts <= 0) throw bad;
        if (!(row.ContainsKey("http_status") && row.IsNull("http_status")) && CloudText.Count(row, "http_status", bad, 599) < 100) throw bad;
        return new WebhookHistoryEvent(id, type, status, task, gen, parts, delivered, attempts, retries, created, expires, row.IsNull("error") ? null : row.Str("error"));
    }
}

/// <summary>A page of connections.</summary>
public sealed record WebhookPage(IReadOnlyList<WebhookConnection> Connections, string? NextCursor);

/// <summary>A page of history events for one connection.</summary>
public sealed record WebhookHistoryPage(WebhookConnection Connection, IReadOnlyList<WebhookHistoryEvent> Events, string? NextCursor);

/// <summary>
/// The <c>automation-webhooks</c> edge function: <c>POST /functions/v1/automation-webhooks {"action","body"}</c> with
/// <c>X-Taskfold-Automation: 1</c> and <c>Cache-Control: no-store</c>.
/// </summary>
public sealed class WebhookClient(Backend backend, Func<string>? newId = null)
{
    const string Path = "/functions/v1/automation-webhooks";
    static readonly IReadOnlyDictionary<string, string> Marker = new Dictionary<string, string> { ["X-Taskfold-Automation"] = "1" };
    readonly Func<string> _id = newId ?? Rec.NewId;

    Task<JsonObject> Call(string action, JsonObject body, string account, string origin, CancellationToken ct)
        => ManagementCalls.ReceiptAsync(backend, Path, action, body, account, origin, Marker, WebhookRules.Invalid, ct: ct);

    static WebhookConnection Subscription(JsonObject receipt, string id)
    {
        var c = WebhookConnection.Parse(receipt.Obj("subscription") ?? throw WebhookRules.Invalid);
        return c.Id == id ? c : throw WebhookRules.Invalid;
    }

    /// <summary>The list body: <c>{limit:25, include_inactive, cursor?}</c>.</summary>
    public static JsonObject ListBody(string? cursor, bool includeInactive)
    {
        var b = new JsonObject { ["limit"] = 25, ["include_inactive"] = includeInactive };
        if (cursor is not null) b["cursor"] = cursor;
        return b;
    }

    /// <summary>Lists connections, 25 per page (at most 50 accepted back).</summary>
    public async Task<WebhookPage> ListAsync(string account, string origin, string? cursor = null, bool includeInactive = false, CancellationToken ct = default)
    {
        var r = await Call("list", ListBody(cursor, includeInactive), account, origin, ct).ConfigureAwait(false);
        if (r.Arr("subscriptions") is not { Count: <= 50 } rows) throw WebhookRules.Invalid;
        var list = rows.Select(n => n is JsonObject o ? WebhookConnection.Parse(o) : throw WebhookRules.Invalid).ToList();
        var ids = list.Select(c => c.Id).ToList();
        if (ids.Distinct().Count() != ids.Count || !(r.IsNull("next_cursor") && r.ContainsKey("next_cursor") || (r.Str("next_cursor") == ids.LastOrDefault() && ids.Count > 0))) throw WebhookRules.Invalid;
        return new WebhookPage(list, r.IsNull("next_cursor") ? null : r.Str("next_cursor"));
    }

    /// <summary>Creates the connection and checks the answer matches the draft (receiver host, name, scope, project, events, lifetime).</summary>
    public async Task<WebhookConnection> CreateAsync(WebhookDraft d, CancellationToken ct = default)
    {
        var c = Subscription(await Call("create", d.Body(), d.Account, d.Origin, ct).ConfigureAwait(false), d.Id);
        if (!WebhookRules.SameReceiverOrigin(c.Origin, d.Endpoint) || c.Name != d.Name || c.Scope != d.Scope || c.Project != d.Project
            || !c.Events.ToHashSet().SetEquals(d.Events) || Math.Abs((c.Expires - c.Created).TotalSeconds - d.Days * 86400.0) >= 0.01) throw WebhookRules.Invalid;
        return c;
    }

    /// <summary>Cancels a setup that never completed; the answer must be <c>{id, cancelled:true}</c>.</summary>
    public async Task CancelAsync(string id, string account, string origin, CancellationToken ct = default)
    {
        var r = await Call("cancel", new JsonObject { ["id"] = id }, account, origin, ct).ConfigureAwait(false);
        if (r.Str("id") != id || !(r["cancelled"] is JsonValue v && v.TryGetValue<bool>(out var b) && b)) throw WebhookRules.Invalid;
    }

    /// <summary>Body for verify (<c>attempt_id</c>), pause/resume (<c>request_id</c>, <c>revision</c>) or revoke. Keep and resend it unchanged after a lost reply.</summary>
    public JsonObject ControlBody(string action, WebhookConnection c)
    {
        var b = new JsonObject { ["id"] = c.Id };
        if (action == "verify") b["attempt_id"] = _id();
        else if (action is "pause" or "resume") { b["request_id"] = _id(); b["revision"] = c.Revision; }
        else if (action != "revoke") throw WebhookRules.Invalid;
        return b;
    }

    /// <summary>Body for retrying one failed delivery.</summary>
    public JsonObject RetryBody(WebhookConnection c, WebhookHistoryEvent e) => new() { ["id"] = c.Id, ["event_id"] = e.Id, ["request_id"] = _id() };

    /// <summary>Sends verify/pause/resume/revoke/retry_delivery and validates the bound confirmation (echoed ids, <c>applied</c>, resulting state).</summary>
    public async Task<WebhookConnection> ControlAsync(string action, JsonObject body, string account, string origin, CancellationToken ct = default)
    {
        if (action is not ("verify" or "pause" or "resume" or "revoke" or "retry_delivery") || body.Str("id") is not { } id) throw WebhookRules.Invalid;
        var r = await Call(action, body, account, origin, ct).ConfigureAwait(false);
        var c = Subscription(r, id);
        bool Echo(JsonObject? o, params string[] keys) => o is not null && keys.All(k => o[k]?.ToJsonString() == body[k]?.ToJsonString());
        bool Applied(JsonObject? o) => o?["applied"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        switch (action)
        {
            case "pause" or "resume":
                if (!Echo(r.Obj("command"), "request_id") || !Applied(r.Obj("command"))) throw WebhookRules.Invalid; break;
            case "revoke":
                if (c.State != "revoked") throw WebhookRules.Invalid; break;
            case "verify":
                if (!Echo(r.Obj("verification"), "attempt_id") || !new[] { "pending", "verified", "retry", "refused", "gone", "expired", "cancelled", "unavailable" }.Contains(r.Obj("verification")!.StrOr("outcome"))) throw WebhookRules.Invalid; break;
            case "retry_delivery":
                if (!Echo(r.Obj("retry"), "request_id", "event_id") || !Applied(r.Obj("retry")) || r.Obj("event") is not { } row || WebhookHistoryEvent.Parse(row).Id != body.Str("event_id")) throw WebhookRules.Invalid; break;
        }
        return c;
    }

    /// <summary>One page of delivery history, 25 per page.</summary>
    public async Task<WebhookHistoryPage> HistoryAsync(string id, string account, string origin, string? cursor = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["id"] = id, ["limit"] = 25 };
        if (cursor is not null) body["cursor"] = cursor;
        var r = await Call("history", body, account, origin, ct).ConfigureAwait(false);
        var c = Subscription(r, id);
        if (r.Arr("events") is not { Count: <= 50 } rows) throw WebhookRules.Invalid;
        var list = rows.Select(n => n is JsonObject o ? WebhookHistoryEvent.Parse(o) : throw WebhookRules.Invalid).ToList();
        var ids = list.Select(e => e.Id).ToList();
        if (ids.Distinct().Count() != ids.Count || !(r.IsNull("next_cursor") && r.ContainsKey("next_cursor") || (r.Str("next_cursor") == ids.LastOrDefault() && ids.Count > 0))) throw WebhookRules.Invalid;
        return new WebhookHistoryPage(c, list, r.IsNull("next_cursor") ? null : r.Str("next_cursor"));
    }
}
