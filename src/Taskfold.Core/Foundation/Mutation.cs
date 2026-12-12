using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// One queued write. Mirrors the Swift <c>Mutation</c>: the id is stable across retries so a
/// lost response is idempotent (it becomes <c>task_generation</c> on a task insert and the
/// action id on ordering and focus writes).
/// </summary>
public sealed class Mutation
{
    public const string Post = "POST", Patch = "PATCH", Delete = "DELETE", Order = "ORDER";
    /// <summary>The method of a queued team completion header (carries <see cref="Completion"/>) and of a queued team batch header (carries <see cref="Batch"/>).</summary>
    public const string TeamComplete = "TEAM_COMPLETE", TeamBatch = "TEAM_BATCH";

    public string Id { get; set; } = Rec.NewId();
    public string Table { get; set; } = "";
    public string RecordId { get; set; } = "";
    public string Method { get; set; } = Post;
    public JsonObject Fields { get; set; } = new();
    public JsonObject? Baseline { get; set; }
    public bool InsertOnly { get; set; }
    /// <summary>For <see cref="Order"/>: the full id list, and the project for sections.</summary>
    public List<string>? OrderIds { get; set; }
    public string? OrderProject { get; set; }
    /// <summary>Number of conflict rebases already attempted (max 4, then the synced version wins).</summary>
    public int Rebases { get; set; }
    /// <summary>
    /// The captured team context of an edit to a team project's task (the Mac's <c>teamTaskScope</c>: account, origin, team, project),
    /// stored as the Mac stores it. Typed access is <see cref="TeamTaskEditScope.Of"/>. Null for every personal write and for queues
    /// written before teams existed.
    /// </summary>
    public JsonObject? TeamScope { get; set; }
    /// <summary>The frozen command of a <see cref="TeamComplete"/> header (the Mac's <c>Mutation.teamCompletion</c>); null for every other write.</summary>
    public TeamCompletion? Completion { get; set; }
    /// <summary>The frozen selection of a <see cref="TeamBatch"/> header (the Mac's <c>Mutation.teamTaskBatch</c>); null for every other write.</summary>
    public TeamTaskBatch? Batch { get; set; }
    /// <summary>Whether this is a team completion or batch header rather than a row write.</summary>
    public bool IsTeamHeader => Completion is not null || Batch is not null || Method is TeamComplete or TeamBatch;

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = Id, ["table"] = Table, ["recordID"] = RecordId, ["method"] = Method,
            ["fields"] = Fields.DeepClone(), ["insertOnly"] = InsertOnly, ["rebases"] = Rebases,
        };
        if (Baseline is not null) o["baseline"] = Baseline.DeepClone();
        if (OrderIds is not null) o["orderIds"] = Rec.ArrayOf(OrderIds);
        if (OrderProject is not null) o["orderProject"] = OrderProject;
        if (TeamScope is not null) o["teamTaskScope"] = TeamScope.DeepClone();
        if (Completion is not null) o["teamCompletion"] = Completion.ToJson();
        if (Batch is not null) o["teamTaskBatch"] = Batch.ToJson();
        return o;
    }

    public static Mutation FromJson(JsonObject o) => new()
    {
        Id = o.StrOr("id", Rec.NewId()), Table = o.StrOr("table"), RecordId = o.StrOr("recordID"),
        Method = o.StrOr("method", Post), Fields = o.Obj("fields")?.Clone() ?? new JsonObject(),
        Baseline = o.Obj("baseline")?.Clone(), InsertOnly = o.Bool("insertOnly"),
        OrderIds = o.Has("orderIds") ? o.Strings("orderIds") : null, OrderProject = o.Str("orderProject"),
        Rebases = o.Int("rebases"), TeamScope = o.Obj("teamTaskScope")?.Clone(),
        Completion = TeamCompletion.FromJson(o.Obj("teamCompletion")), Batch = TeamTaskBatch.FromJson(o.Obj("teamTaskBatch")),
    };
}

/// <summary>Everything held locally: the last server rows with pending writes replayed on top, plus the queue.</summary>
public sealed class Snapshot
{
    public Dictionary<string, List<JsonObject>> Tables { get; set; } = new();
    public List<Mutation> Pending { get; set; } = new();

    public List<JsonObject> Rows(string table) => Tables.TryGetValue(table, out var rows) ? rows : Tables[table] = new List<JsonObject>();
    public JsonObject? Find(string table, string id) => Rows(table).FirstOrDefault(r => r.Id() == id);

    public JsonObject ToJson()
    {
        var tables = new JsonObject();
        foreach (var (name, rows) in Tables)
        {
            var a = new JsonArray();
            foreach (var r in rows) a.Add(r.DeepClone());
            tables[name] = a;
        }
        var pending = new JsonArray();
        foreach (var m in Pending) pending.Add(m.ToJson());
        return new JsonObject { ["version"] = 1, ["tables"] = tables, ["pending"] = pending };
    }

    public static Snapshot FromJson(JsonObject o)
    {
        var s = new Snapshot();
        if (o.Obj("tables") is { } tables)
            foreach (var (name, node) in tables)
                if (node is JsonArray a) s.Tables[name] = a.OfType<JsonObject>().Select(r => r.Clone()).ToList();
        if (o.Arr("pending") is { } pending)
            s.Pending = pending.OfType<JsonObject>().Select(Mutation.FromJson).ToList();
        return s;
    }

    public Snapshot Clone() => FromJson(ToJson());
}

/// <summary>Backend location. The key is the public client key the Mac and iOS apps also ship.</summary>
public sealed record BackendConfig(string Url, string Key)
{
    public static readonly BackendConfig Hosted = new(
        "https://zqxflydiyfjeedqvyova.supabase.co",
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6InpxeGZseWRpeWZqZWVkcXZ5b3ZhIiwicm9sZSI6ImFub24iLCJpYXQiOjE3NjM0ODM2NDksImV4cCI6MjA3OTA1OTY0OX0.OjroyFdSajfuzUvO8N7wA1VntLd_dfnPnPDG1M06FKQ");
    public const string OAuthRedirect = "taskfold://auth/callback";
}
