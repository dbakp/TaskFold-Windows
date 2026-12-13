using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// A transport that never leaves the process, plus the fixture people, shared project and conversation that previews and self tests use.
/// It answers the cloud endpoints the app screens call (comments, mentions, automation keys, webhooks, email routes, account removal) from memory,
/// in the shapes the Core clients validate. Every request it sees is recorded. Nothing here can reach the hosted backend.
/// </summary>
public sealed class PreviewCloudHandler : HttpMessageHandler
{
    public const string Sam = "f1781000-0000-4000-8000-000000000002";
    public const string Priya = "f1781000-0000-4000-8000-000000000003";
    public const string Gen = "f1781000-0000-4000-8000-0000000000a1";
    public const string Origin = "https://preview.invalid";

    readonly object _gate = new();
    readonly List<JsonObject> _comments = new();
    readonly List<JsonObject> _mentions = new();
    readonly List<JsonObject> _keys = new();
    readonly List<JsonObject> _hooks = new();
    readonly List<JsonObject> _routes = new();
    int _clock;
    public List<(string Method, string Path, string Body)> Requests { get; } = new();
    public string Me { get; }

    public PreviewCloudHandler(string me) { Me = me; }

    static string Stamp(int n) => "2026-12-04T09:" + (n % 60).ToString("D2") + ":00.123456+00:00";

    public JsonObject AddComment(string id, string task, string project, string author, string body, IEnumerable<string>? mentions = null, int revision = 1)
    {
        var row = new JsonObject
        {
            ["id"] = id, ["task_id"] = task, ["task_generation"] = Gen, ["project_id"] = project, ["author_id"] = author, ["body"] = body,
            ["mention_ids"] = new JsonArray((mentions ?? []).Select(m => (JsonNode?)JsonValue.Create(m)).ToArray()), ["revision"] = revision,
            ["created_at"] = Stamp(_clock++), ["updated_at"] = Stamp(_clock), ["deleted_at"] = null,
        };
        lock (_gate) _comments.Add(row);
        return row;
    }

    public JsonObject AddMention(string id, string commentId, bool read = false)
    {
        var row = new JsonObject { ["id"] = id, ["comment_id"] = commentId, ["recipient_id"] = Me, ["revision"] = 1, ["created_at"] = Stamp(_clock++).Replace(".123456+00:00", "Z"), ["read_at"] = read ? "2026-12-04T10:00:00Z" : null };
        lock (_gate) _mentions.Add(row);
        return row;
    }

    public void AddKey(string name, params string[] scopes)
    {
        var id = Rec.NewId();
        lock (_gate) _keys.Add(KeyRow(id, name, scopes, 90));
    }

    public void AddHook(string name, string endpointOrigin, params string[] events)
    {
        lock (_gate) _hooks.Add(HookRow(Rec.NewId(), name, endpointOrigin, events, "active", 90));
    }

    public void AddRoute(string name)
    {
        var id = Rec.NewId();
        lock (_gate) _routes.Add(RouteRow(id, name));
    }

    static JsonObject KeyRow(string id, string name, IEnumerable<string> scopes, int days) => new()
    {
        ["id"] = id, ["name"] = name, ["prefix"] = "tfk_v1_" + id.Replace("-", "")[..8], ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
        ["created_at"] = "2026-12-01T08:00:00Z", ["expires_at"] = DateTimeOffset.Parse("2026-12-01T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture).AddDays(days).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["revoked_at"] = null, ["last_used_at"] = null,
    };

    static JsonObject HookRow(string id, string name, string origin, IEnumerable<string> events, string state, int days) => new()
    {
        ["id"] = id, ["revision"] = Rec.NewId(), ["name"] = name, ["origin"] = origin, ["scope"] = "all", ["state"] = state, ["project_id"] = null,
        ["events"] = new JsonArray(events.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()), ["created_at"] = "2026-12-01T08:00:00Z",
        ["expires_at"] = DateTimeOffset.Parse("2026-12-01T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture).AddDays(days).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["verified_at"] = "2026-12-01T08:05:00Z", ["revoked_at"] = null,
        ["delivery"] = new JsonObject
        {
            ["version"] = 1, ["pending"] = 0, ["retained_bytes"] = 0, ["missed"] = 0, ["delivered"] = 12, ["failed"] = 0, ["capture_issue"] = null, ["blocked_reason"] = null,
            ["last_error"] = null, ["missed_since"] = null, ["missed_until"] = null, ["last_success"] = "2026-12-04T07:00:00Z", ["last_failure"] = null,
        },
    };

    static JsonObject RouteRow(string id, string name) => new()
    {
        ["id"] = id, ["name"] = name, ["sender_email"] = "me@example.com", ["state"] = "active", ["project_id"] = null, ["rotated_to"] = null, ["alias_domain"] = "capture.example.com",
        ["revision"] = 1, ["created_at"] = "2026-12-01T08:00:00Z", ["updated_at"] = "2026-12-01T08:00:00Z", ["accept_after"] = "2026-12-01T08:00:00Z",
    };

    static HttpResponseMessage Json(JsonNode node, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.PathAndQuery;
        lock (_gate) Requests.Add((request.Method.Method, path, body));
        lock (_gate) return Route(request.Method.Method, path, body);
    }

    HttpResponseMessage Route(string method, string path, string body)
    {
        if (method == "GET" && path.StartsWith("/rest/v1/task_comments", StringComparison.Ordinal))
        {
            if (path.Contains("id=in.(", StringComparison.Ordinal))
            {
                var ids = path[(path.IndexOf("id=in.(", StringComparison.Ordinal) + 7)..].Split(')')[0].Split(',');
                return Json(new JsonArray(_comments.Where(c => ids.Contains(c.StrOr("id"))).Select(c => (JsonNode?)c.DeepClone()).ToArray()));
            }
            var task = Query(path, "task_id");
            return Json(new JsonArray(_comments.Where(c => c.StrOr("task_id") == task).Reverse<JsonObject>().Select(c => (JsonNode?)c.DeepClone()).ToArray()));
        }
        if (method == "GET" && path.StartsWith("/rest/v1/task_mentions", StringComparison.Ordinal))
        {
            var unread = path.Contains("read_at=is.null", StringComparison.Ordinal);
            return Json(new JsonArray(_mentions.Where(m => !unread || m.IsNull("read_at")).Reverse<JsonObject>().Select(m => (JsonNode?)m.DeepClone()).ToArray()));
        }
        if (method == "POST" && path.StartsWith("/rest/v1/rpc/taskfold_write_comment", StringComparison.Ordinal)) return WriteComment(Rec.ParseObject(body));
        if (method == "POST" && path.StartsWith("/rest/v1/rpc/taskfold_mark_mention", StringComparison.Ordinal)) return MarkMention(Rec.ParseObject(body));
        if (method == "POST" && path.StartsWith("/rest/v1/rpc/taskfold_mentions_summary", StringComparison.Ordinal))
            return Json(new JsonObject { ["total"] = _mentions.Count, ["unread"] = _mentions.Count(m => m.IsNull("read_at")) });
        if (method == "POST" && path.StartsWith("/functions/v1/automation-keys", StringComparison.Ordinal)) return Keys(Rec.ParseObject(body));
        if (method == "POST" && path.StartsWith("/functions/v1/automation-webhooks", StringComparison.Ordinal)) return Hooks(Rec.ParseObject(body));
        if (method == "POST" && path.StartsWith("/functions/v1/email-routes", StringComparison.Ordinal)) return Routes(Rec.ParseObject(body));
        if (method == "POST" && path.StartsWith("/functions/v1/delete-account", StringComparison.Ordinal))
            return Json(body.Contains("prepare", StringComparison.Ordinal) ? new JsonObject { ["account"] = Me, ["prepared"] = true, ["proof"] = "preview-proof-0123456789abcdef" } : new JsonObject { ["account"] = Me, ["deleted"] = true });
        return Json(new JsonObject { ["error"] = "not scripted: " + method + " " + path }, 599);
    }

    static string Query(string path, string key)
    {
        var q = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";
        foreach (var part in q.Split('&')) if (part.StartsWith(key + "=eq.", StringComparison.Ordinal)) return part[(key.Length + 4)..];
        return "";
    }

    HttpResponseMessage WriteComment(JsonObject p)
    {
        var id = p.StrOr("_comment_id");
        var deleting = p.Bool("_delete");
        var expected = p.Long("_expected_revision") ?? 0;
        var row = _comments.FirstOrDefault(c => c.StrOr("id") == id);
        if (row is null)
        {
            row = AddComment(id, p.StrOr("_task_id"), p.StrOr("_project_id"), Me, p.StrOr("_body"), p.Arr("_mentions")?.Select(n => n?.ToString() ?? "") ?? []);
        }
        else
        {
            row["revision"] = expected + 1; row["updated_at"] = Stamp(_clock++);
            if (deleting) { row["body"] = ""; row["mention_ids"] = new JsonArray(); row["deleted_at"] = Stamp(_clock); }
            else { row["body"] = p.StrOr("_body"); row["mention_ids"] = (p["_mentions"] ?? new JsonArray()).DeepClone(); }
        }
        return Json(new JsonObject { ["status"] = "saved", ["operation_id"] = p.StrOr("_operation_id"), ["acknowledged_revision"] = row["revision"]!.DeepClone(), ["current"] = row.DeepClone() });
    }

    HttpResponseMessage MarkMention(JsonObject p)
    {
        var row = _mentions.First(m => m.StrOr("id") == p.StrOr("_mention_id"));
        row["revision"] = (p.Long("_expected_revision") ?? 0) + 1;
        row["read_at"] = p.Bool("_read") ? "2026-12-04T10:30:00Z" : null;
        return Json(new JsonObject { ["status"] = "saved", ["operation_id"] = p.StrOr("_operation_id"), ["acknowledged_revision"] = row["revision"]!.DeepClone(), ["current"] = row.DeepClone() });
    }

    HttpResponseMessage Keys(JsonObject call)
    {
        var action = call.StrOr("action"); var b = call.Obj("body") ?? new JsonObject();
        switch (action)
        {
            case "list":
                return Json(new JsonObject { ["account"] = Me, ["keys"] = new JsonArray(_keys.Where(k => k.IsNull("revoked_at")).Select(k => (JsonNode?)k.DeepClone()).ToArray()), ["next_cursor"] = _keys.Count(k => k.IsNull("revoked_at")) == 0 ? null : _keys.Last(k => k.IsNull("revoked_at")).StrOr("id") });
            case "create":
                var row = KeyRow(b.StrOr("id"), b.StrOr("name"), (b.Arr("scopes") ?? []).Select(s => s!.ToString()), (int)(b.Long("ttl_days") ?? 90));
                _keys.Add(row);
                return Json(new JsonObject { ["account"] = Me, ["key"] = row.DeepClone() });
            case "revoke":
                var k = _keys.First(x => x.StrOr("id") == b.StrOr("id")); k["revoked_at"] = "2026-12-04T11:00:00Z";
                return Json(new JsonObject { ["account"] = Me, ["key"] = k.DeepClone() });
            default:
                _keys.RemoveAll(x => x.StrOr("id") == b.StrOr("id"));
                return Json(new JsonObject { ["account"] = Me, ["id"] = b.StrOr("id"), ["cancelled"] = true });
        }
    }

    HttpResponseMessage Hooks(JsonObject call)
    {
        var action = call.StrOr("action"); var b = call.Obj("body") ?? new JsonObject();
        JsonObject Sub(JsonObject h) => new() { ["account"] = Me, ["subscription"] = h.DeepClone() };
        switch (action)
        {
            case "list":
                var live = _hooks.Where(h => h.StrOr("state") is not ("revoked" or "expired")).ToList();
                return Json(new JsonObject { ["account"] = Me, ["subscriptions"] = new JsonArray(live.Select(h => (JsonNode?)h.DeepClone()).ToArray()), ["next_cursor"] = live.Count == 0 ? null : live.Last().StrOr("id") });
            case "create":
                var endpoint = new Uri(b.StrOr("endpoint"));
                var h2 = HookRow(b.StrOr("id"), b.StrOr("name"), endpoint.GetLeftPart(UriPartial.Authority), (b.Arr("events") ?? []).Select(e => e!.ToString()), "pending", (int)(b.Long("ttl_days") ?? 90));
                _hooks.Add(h2);
                return Json(Sub(h2));
            case "revoke":
                var r = _hooks.First(x => x.StrOr("id") == b.StrOr("id")); r["state"] = "revoked"; r["revoked_at"] = "2026-12-04T11:00:00Z";
                return Json(Sub(r));
            case "verify":
                var v = _hooks.First(x => x.StrOr("id") == b.StrOr("id")); v["state"] = "active";
                var o = Sub(v); o["verification"] = new JsonObject { ["attempt_id"] = b.StrOr("attempt_id"), ["outcome"] = "verified" };
                return Json(o);
            default:
                return Json(new JsonObject { ["account"] = Me, ["id"] = b.StrOr("id"), ["cancelled"] = true });
        }
    }

    HttpResponseMessage Routes(JsonObject call)
    {
        var action = call.StrOr("action"); var b = call.Obj("body") ?? new JsonObject();
        if (action == "list")
            return Json(new JsonObject { ["account"] = Me, ["protocol"] = 2, ["available"] = true, ["domain"] = "capture.example.com", ["routes"] = new JsonArray(_routes.Select(x => (JsonNode?)x.DeepClone()).ToArray()) });
        if (action == "create")
        {
            var row = RouteRow(b.StrOr("id"), b.StrOr("name")); _routes.Add(row);
            return Json(new JsonObject { ["account"] = Me, ["protocol"] = 2, ["route"] = row.DeepClone() });
        }
        var target = _routes.First(x => x.StrOr("id") == b.StrOr("id"));
        target["state"] = action == "revoke" ? "revoked" : action == "pause" ? "paused" : "active";
        return Json(new JsonObject { ["account"] = Me, ["protocol"] = 2, ["route"] = target.DeepClone() });
    }
}

/// <summary>Installs the scripted cloud and builds the shared-project fixtures.</summary>
public static class PreviewCloud
{
    public static PreviewCloudHandler Handler { get; private set; } = new(AppHost.LocalUserId);

    /// <summary>Installs a scripted backend signed in as the local user. Previews and self tests only.</summary>
    public static PreviewCloudHandler Install()
    {
        var me = AppHost.LocalUserId;
        Handler = new PreviewCloudHandler(me);
        var user = new SessionUser(new JsonObject { ["id"] = me, ["email"] = "you@example.com" });
        var backend = new Backend(new BackendConfig(PreviewCloudHandler.Origin, "preview-key"), Handler, null, null,
            new Session("access", "refresh", DateTimeOffset.UtcNow.AddYears(5).ToUnixTimeSeconds(), user));
        CloudServices.UseFake(backend, Handler);
        ConversationService.Shared.Clear(); MentionState.Reset();
        return Handler;
    }

    /// <summary>Makes "Website relaunch" a shared project with two people, gives its tasks a real generation and assigns two of them.</summary>
    public static string ShareWebsite(AppHost host)
    {
        MemberDirectory.Clear();
        var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        var id = project.Id();
        void Person(string user, string name, string email)
            => host.Snapshot.Rows("project_collaborators").Add(new JsonObject { ["id"] = Rec.NewId(), ["project_id"] = id, ["user_id"] = user, ["invited_email"] = email, ["role"] = "editor", ["status"] = "accepted", ["display_name"] = name, ["created_at"] = "2026-11-01T09:00:00Z" });
        Person(PreviewCloudHandler.Sam, "Sam Rivera", "sam@example.com");
        Person(PreviewCloudHandler.Priya, "Priya Nair", "priya@example.com");
        var tasks = host.Rows("tasks").Where(t => t.StrOr("project_id") == id).ToList();
        foreach (var t in tasks) t["task_generation"] = PreviewCloudHandler.Gen;
        if (tasks.Count > 0) tasks[0]["assigned_to"] = PreviewCloudHandler.Sam;
        if (tasks.Count > 1) tasks[1]["assigned_to"] = host.UserId;
        return id;
    }
}
