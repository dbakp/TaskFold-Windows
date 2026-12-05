using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Small JSON helpers with the Swift client's "missing versus null" semantics.</summary>
internal static class J
{
    /// <summary>Swift <c>Optional&lt;JSON&gt;</c> equality: both absent are equal; absent never equals a present null.</summary>
    public static bool SameOpt(JsonObject a, JsonObject b, string key)
    {
        var ha = a.ContainsKey(key); var hb = b.ContainsKey(key);
        if (ha != hb) return false;
        return !ha || JsonNode.DeepEquals(a[key], b[key]);
    }

    public static bool Eq(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();

    public static string ItemId(JsonNode? n)
    {
        if (n is not JsonObject o || o["id"] is not JsonValue v) return "";
        return v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
    }

    public static bool IsJsonNull(JsonNode? n) => n is null;

    /// <summary>The value a field reads as in Swift: absent is JSON null.</summary>
    public static JsonNode? Read(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? v : null;

    /// <summary>Row copy with the given fields laid over it. Values are cloned so rows never share nodes.</summary>
    public static JsonObject Merged(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (k, v) in fields) copy[k] = v?.DeepClone();
        return copy;
    }

    public static JsonObject CloneFields(JsonObject fields) => fields.Clone();
}

/// <summary>Task kinds: missing or false is a task, true is a heading, anything else is unsupported.</summary>
internal static class TaskKind
{
    public static int Of(JsonObject row) => row.TryGetPropertyValue("is_heading", out var v)
        ? v switch { null => 0, JsonValue jv when jv.GetValueKind() == JsonValueKind.False => 0, JsonValue jv when jv.GetValueKind() == JsonValueKind.True => 1, _ => 2 }
        : 0;
}

/// <summary>
/// A local prediction follows the server counter; only the server owns confirmed revisions
/// (<c>completion_version</c>). Port of the Mac <c>TaskCompletionRevision</c>.
/// </summary>
public static class TaskCompletionRevision
{
    /// <summary>True when the fields touch completion state: completed, completed_at or is_heading.</summary>
    public static bool Touches(JsonObject fields) => fields.ContainsKey("completed") || fields.ContainsKey("completed_at") || fields.ContainsKey("is_heading");

    /// <summary>
    /// The baseline a PATCH carries: the original values of the changed keys, plus <c>task_generation</c>,
    /// and, when completion state is touched, <c>completion_version</c> (default 0) and <c>is_heading</c>.
    /// Changing <c>is_heading</c> also needs <c>completed</c> and <c>completed_at</c>.
    /// </summary>
    public static JsonObject EditBaseline(JsonObject fields, JsonObject original)
    {
        var baseline = new JsonObject();
        foreach (var key in fields.Select(k => k.Key)) baseline[key] = J.Read(original, key)?.DeepClone();
        baseline["task_generation"] = J.Read(original, "task_generation")?.DeepClone();
        if (Touches(fields))
        {
            baseline["completion_version"] = original.ContainsKey("completion_version") ? J.Read(original, "completion_version")?.DeepClone() : JsonValue.Create(0);
            if (original.ContainsKey("is_heading") || fields.ContainsKey("is_heading")) baseline["is_heading"] = J.Read(original, "is_heading")?.DeepClone();
        }
        if (fields.ContainsKey("is_heading"))
        {
            baseline["completed"] = J.Read(original, "completed")?.DeepClone();
            baseline["completed_at"] = J.Read(original, "completed_at")?.DeepClone();
        }
        return baseline;
    }

    /// <summary>
    /// Normalises a mutation before it is queued. Tasks PATCH: strips <c>completion_version</c> and
    /// <c>task_generation</c> from the fields and fills a missing baseline (or its generation / completion version)
    /// from <paramref name="existing"/>. Tasks POST: forces <c>completion_version</c> 0, sets <c>task_generation</c>
    /// to the mutation id (lowercase) when absent, and marks the write insert-only.
    /// </summary>
    public static Mutation Capturing(Mutation change, JsonObject? existing)
    {
        change = change.Copy();
        if (change.Table == "tasks" && change.Method == Mutation.Patch)
        {
            change.Fields.Remove("completion_version");
            change.Fields.Remove("task_generation");
            if (existing is not null)
            {
                change.Baseline ??= EditBaseline(change.Fields, existing);
                if (!change.Baseline.ContainsKey("task_generation")) change.Baseline["task_generation"] = J.Read(existing, "task_generation")?.DeepClone();
            }
        }
        if (change.Table == "tasks" && change.Method == Mutation.Patch && Touches(change.Fields) && existing is not null)
        {
            change.Baseline ??= EditBaseline(change.Fields, existing);
            if (!change.Baseline.ContainsKey("completion_version"))
                change.Baseline["completion_version"] = existing.ContainsKey("completion_version") ? J.Read(existing, "completion_version")?.DeepClone() : JsonValue.Create(0);
        }
        if (change.Table == "tasks" && change.Method == Mutation.Post)
        {
            change.Fields["completion_version"] = 0;
            if (change.Fields["task_generation"] is null) change.Fields["task_generation"] = change.Id.ToLowerInvariant();
            change.InsertOnly = true;
        }
        return change;
    }

    /// <summary>
    /// The row as it will look after applying <paramref name="fields"/>. <c>task_generation</c> is never taken
    /// from the fields. When completion state really changed and no counter was given, the local counter goes up by one.
    /// </summary>
    public static JsonObject Applying(JsonObject fields, JsonObject old)
    {
        var row = old.Clone();
        foreach (var (k, v) in fields)
            if (k != "task_generation") row[k] = v?.DeepClone();
        if (!fields.ContainsKey("completion_version") && Touches(fields)
            && (old.Bool("completed") != row.Bool("completed") || InstantKey(J.Read(old, "completed_at")) != InstantKey(J.Read(row, "completed_at")) || TaskKind.Of(old) != TaskKind.Of(row)))
            row["completion_version"] = (old.Long("completion_version") ?? 0) + 1;
        return row;
    }

    static string InstantKey(JsonNode? value)
    {
        if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && Wire.ParseInstant(v.GetValue<string>()) is { } t) return "t:" + t.UtcTicks;
        return value?.ToJsonString() ?? "null";
    }
}

/// <summary>
/// Each task incarnation has a generation (the creating mutation's id). An action recorded against one
/// incarnation never applies to a task recreated under the same id.
/// </summary>
public static class TaskGeneration
{
    public static bool PermitsLocalAction(Mutation change, JsonObject? existing)
    {
        if (change.Table != "tasks" || change.Method is not (Mutation.Patch or Mutation.Delete) || change.Baseline is null || existing is null) return true;
        return JsonNode.DeepEquals(J.Read(existing, "task_generation"), J.Read(change.Baseline, "task_generation"));
    }
}

/// <summary>
/// Merges a local edit over a newer remote value without erasing what only the remote changed.
/// Labels merge as set membership; comments and attachments merge item by item; objects merge per key.
/// </summary>
public static class TaskEdit
{
    public static JsonNode? KeepingLocal(string field, JsonNode? @base, JsonNode? desired, JsonNode? remote)
    {
        var merged = CollectionEdit(field, @base, desired, remote, out var handled);
        return handled ? merged : KeepingLocal(@base, desired, remote);
    }

    // 'handled' tells a collection merge apart from "this field is not a collection".
    internal static JsonNode? CollectionEdit(string field, JsonNode? @base, JsonNode? desired, JsonNode? remote, out bool handled)
    {
        handled = false;
        if (field == "labels")
        {
            var r = LabelMembershipEdit(@base, desired, remote);
            if (r is null) return null;
            handled = true; return r;
        }
        if (field is not ("comments" or "attachments")) return null;
        JsonNode?[] values = [@base ?? new JsonArray(), desired ?? new JsonArray(), remote ?? new JsonArray()];
        if (values.Any(v => v is not JsonArray)) return null;
        foreach (var v in values)
        {
            var ids = ((JsonArray)v!).Select(J.ItemId).ToList();
            if (ids.Contains("") || ids.Distinct().Count() != ids.Count) return null;
        }
        handled = true;
        if (J.Eq(desired, @base)) return J.Clone(remote);
        if (J.Eq(remote, @base) || J.Eq(remote, desired)) return J.Clone(desired);
        return KeepingLocal(values[0], values[1], values[2]);
    }

    static List<string>? LabelMembers(JsonNode? value)
    {
        if (value is null) return new();
        if (value is not JsonArray a) return null;
        var result = new List<string>();
        foreach (var item in a)
        {
            if (item is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
            var s = v.GetValue<string>();
            if (s.Length == 0 || result.Contains(s)) return null;
            result.Add(s);
        }
        return result;
    }

    static JsonNode? LabelMembershipEdit(JsonNode? @base, JsonNode? desired, JsonNode? remote)
    {
        var before = LabelMembers(@base); var after = LabelMembers(desired); var current = LabelMembers(remote);
        if (before is null || after is null || current is null) return null;
        var removed = before.Except(after).ToHashSet();
        var added = after.Except(before).ToHashSet();
        var result = current.Where(x => !removed.Contains(x)).ToList();
        foreach (var v in after) if (added.Contains(v) && !result.Contains(v)) result.Add(v);
        return Rec.ArrayOf(result);
    }

    /// <summary>The generic three-way merge: the local value wins unless the remote already holds it or never moved.</summary>
    public static JsonNode? KeepingLocal(JsonNode? @base, JsonNode? desired, JsonNode? remote)
    {
        if (J.Eq(desired, @base)) return J.Clone(remote);
        if (J.Eq(remote, @base) || J.Eq(remote, desired)) return J.Clone(desired);
        if (@base is JsonObject b && desired is JsonObject d && remote is JsonObject c)
        {
            var result = c.Clone();
            foreach (var key in b.Select(k => k.Key).Union(d.Select(k => k.Key)).ToList())
            {
                if (J.SameOpt(b, d, key)) continue;
                if (d.ContainsKey(key))
                    result[key] = KeepingLocal(key, J.Read(b, key), d[key], J.Read(c, key));
                else
                {
                    var merged = CollectionEdit(key, J.Read(b, key), null, J.Read(c, key), out var handled);
                    if (handled) result[key] = merged; else result.Remove(key);
                }
            }
            return result;
        }
        if (@base is JsonArray ba && desired is JsonArray da && remote is JsonArray ca
            && new[] { ba, da, ca }.All(items => { var ids = items.Select(J.ItemId).ToList(); return !ids.Contains("") && ids.Distinct().Count() == ids.Count; }))
        {
            var before = ba.ToDictionary(J.ItemId, x => x);
            var after = da.ToDictionary(J.ItemId, x => x);
            var result = new JsonArray();
            foreach (var item in ca)
            {
                var id = J.ItemId(item);
                if (!before.TryGetValue(id, out var old)) { result.Add((after.TryGetValue(id, out var a) ? a : item)?.DeepClone()); continue; }
                if (!after.TryGetValue(id, out var wanted)) continue;
                result.Add(KeepingLocal(old, wanted, item));
            }
            var remoteIds = ca.Select(J.ItemId).ToHashSet();
            foreach (var item in da)
            {
                var id = J.ItemId(item);
                if (!remoteIds.Contains(id) && (!before.TryGetValue(id, out var old) || !J.Eq(old, item))) result.Add(item?.DeepClone());
            }
            return result;
        }
        return J.Clone(desired);
    }
}
