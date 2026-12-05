using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests;

/// <summary>Helpers shared by the task tree, completion and task kind tests (Swift <c>Record</c>/<c>JSON</c> literal conveniences).</summary>
internal static class TT
{
    /// <summary>A JSON object from key/value pairs (null values become JSON null).</summary>
    public static JsonObject Obj(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    public static JsonArray Arr(params JsonNode?[] items) => new(items);

    public static JsonNode Num(double v) => Row.Num(v);

    /// <summary>Swift <c>Record.task(user:)</c>: the default task row with a random id and generation.</summary>
    public static JsonObject NewTask(string user, string project = "", string? createdAt = null) => Obj(
        ("id", Guid.NewGuid().ToString().ToLowerInvariant()), ("user_id", user), ("title", ""), ("description", ""), ("completed", false),
        ("completion_version", 0), ("task_generation", Guid.NewGuid().ToString().ToLowerInvariant()), ("priority", 4),
        ("project_id", project.Length == 0 ? null : project), ("due_date", null),
        ("created_at", createdAt ?? Wire.Instant(DateTimeOffset.UtcNow)), ("labels", Arr()), ("comments", Arr()),
        ("attachments", Arr()), ("reminders", Arr()), ("is_recurring", false));

    /// <summary>A PATCH edit as the Swift tests build it with <c>Mutation(table:recordID:method:fields:)</c> (no baseline).</summary>
    public static RowEdit Patch(string id, JsonObject fields) => new() { RecordId = id, Method = Mutation.Patch, Fields = fields };

    public static RowEdit Delete(string id) => new() { RecordId = id, Method = Mutation.Delete };

    /// <summary>Semantic row equality (4 equals 4.0; a missing column differs from a null one, as Swift dictionary equality).</summary>
    public static void SameRow(JsonObject expected, JsonObject actual) => Assert.True(Row.Eq(expected, actual), Rec.Text(expected) + " != " + Rec.Text(actual));

    public static void SameNode(JsonNode? expected, JsonNode? actual) => Assert.True(Row.Eq(expected, actual), Rec.Text(expected) + " != " + Rec.Text(actual));

    public static void SameRows(IEnumerable<JsonObject> expected, IEnumerable<JsonObject> actual)
    {
        var e = expected.ToList(); var a = actual.ToList();
        Assert.Equal(e.Count, a.Count);
        for (var i = 0; i < e.Count; i++) SameRow(e[i], a[i]);
    }

    /// <summary>A missing field and a null field are the same stored value.</summary>
    public static List<JsonObject> Normalized(IEnumerable<JsonObject> rows)
        => rows.OrderBy(r => r.Id(), StringComparer.Ordinal).Select(r =>
        {
            var o = new JsonObject();
            foreach (var (k, v) in r) if (v is not null) o[k] = v.DeepClone();
            return o;
        }).ToList();

    public static List<string> Ids(IEnumerable<JsonObject> rows) => rows.Select(r => r.Id()).ToList();
}
