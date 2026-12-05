using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A project, section, label or collaborator as seen by a filter (Swift <c>FilterReference</c>).</summary>
public sealed record FilterReference(string Id, string Name, string? ProjectId = null, string? ParentId = null, bool Unavailable = false, bool? Shared = null)
{
    /// <summary>References for project rows; a null collaborator catalog is unhydrated, not proof of no sharing.</summary>
    public static List<FilterReference> Projects(IReadOnlyList<JsonObject> rows, IReadOnlyList<JsonObject>? collaborators = null, string userId = "")
    {
        var hidden = ProjectOrganization.ArchivedIds(rows);
        var sharing = ProjectSharing.Catalog(rows, collaborators, userId);
        return rows.Select(r => new FilterReference(r.Id(), TaskRow.Name(r), null, r.StrOr("parent_id").Length == 0 ? null : r.StrOr("parent_id"), hidden.Contains(r.Id()), sharing.TryGetValue(r.Id(), out var s) ? s : null)).ToList();
    }
}

/// <summary>Read-only classification of the synchronized, RLS-filtered membership catalog.</summary>
public static class ProjectSharing
{
    /// <summary>Project id to "has an accepted collaborator other than the owner"; absent when unknown.</summary>
    public static Dictionary<string, bool> Catalog(IReadOnlyList<JsonObject> projects, IReadOnlyList<JsonObject>? collaborators, string userId)
    {
        var result = new Dictionary<string, bool>();
        if (userId.Length == 0 || collaborators is null || !collaborators.All(c => TaskRow.IsString(c["project_id"]) && TaskRow.TextOf(c["project_id"]).Length > 0)) return result;
        var projectGroups = projects.GroupBy(p => p.Id());
        var memberGroups = collaborators.GroupBy(c => c.StrOr("project_id")).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var g in projectGroups)
        {
            var rows = g.ToList(); var id = g.Key;
            if (rows.Count != 1 || id.Length == 0) continue;
            if (!TaskRow.IsString(rows[0]["user_id"]) || TaskRow.TextOf(rows[0]["user_id"]).Length == 0) continue;
            var owner = rows[0].StrOr("user_id");
            var members = memberGroups.TryGetValue(id, out var m) ? m : new List<JsonObject>();
            bool valid = members.All(row =>
            {
                if (!TaskRow.IsString(row["status"]) || TaskRow.TextOf(row["status"]) is not ("pending" or "accepted" or "declined")) return false;
                if (TaskRow.TextOf(row["status"]) == "accepted") return TaskRow.IsString(row["user_id"]) && TaskRow.TextOf(row["user_id"]).Length > 0;
                return true;
            });
            if (!valid) continue;
            var accepted = members.Where(x => x.StrOr("status") == "accepted").Select(x => x.StrOr("user_id")).ToHashSet();
            if (owner != userId && !accepted.Contains(userId)) continue;
            accepted.Remove(owner);
            result[id] = accepted.Count > 0;
        }
        return result;
    }
}

/// <summary>Account-compatible project organization (archive inheritance and descendants).</summary>
public static class ProjectOrganization
{
    /// <summary>Maximum nesting depth of projects.</summary>
    public const int MaximumDepth = 20;

    /// <summary>Ids hidden by their own or an inherited archive flag.</summary>
    public static HashSet<string> ArchivedIds(IReadOnlyList<JsonObject> projects)
    {
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in projects) rows.TryAdd(p.Id(), p);
        var results = new Dictionary<string, bool>();
        foreach (var start in projects)
        {
            if (results.ContainsKey(start.Id())) continue;
            var cursor = start.Id(); var path = new List<string>(); var seen = new HashSet<string>(); bool hidden = false;
            while (rows.TryGetValue(cursor, out var row))
            {
                if (results.TryGetValue(cursor, out var saved)) { hidden = saved; break; }
                if (!seen.Add(cursor)) { hidden = true; break; }
                path.Add(cursor);
                if (row.Bool("is_archived")) { hidden = true; break; }
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (!rows.ContainsKey(parent)) { hidden = row.Bool("ancestor_archived"); break; }
                cursor = parent;
            }
            foreach (var id in path) results[id] = hidden;
        }
        return results.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet();
    }

    /// <summary>A project and all of its descendants.</summary>
    public static HashSet<string> Descendants(string id, IReadOnlyList<JsonObject> projects)
    {
        var result = new HashSet<string> { id }; var queue = new List<string> { id }; int index = 0;
        var children = projects.GroupBy(p => p.StrOr("parent_id")).ToDictionary(g => g.Key, g => g.ToList());
        while (index < queue.Count)
        {
            if (children.TryGetValue(queue[index], out var kids))
                foreach (var row in kids) if (result.Add(row.Id())) queue.Add(row.Id());
            index++;
        }
        return result;
    }
}

/// <summary>A name or tree pattern resolved once per catalog (Swift <c>FilterNameBinding</c>).</summary>
public sealed class FilterNameBinding
{
    /// <summary>Predicate field.</summary>
    public string Field { get; init; } = "";
    /// <summary>Predicate value.</summary>
    public string Value { get; init; } = "";
    /// <summary>Matching ids.</summary>
    public HashSet<string> Ids { get; init; } = new();
    /// <summary>Matching names.</summary>
    public HashSet<string> Names { get; init; } = new();
    /// <summary>Matching people (assignee name patterns).</summary>
    public HashSet<FilterReference> People { get; init; } = new();
    /// <summary>Ids that were readable at all (null when not tracked).</summary>
    public HashSet<string>? AvailableIds { get; init; }
}

/// <summary>Resolve only the accessible graph; a shared project may have an unshared parent.</summary>
public static class FilterProjectTree
{
    /// <summary>Binding of a target project and its readable descendants.</summary>
    public static FilterNameBinding Binding(string target, IReadOnlyList<FilterReference> projects)
    {
        var grouped = projects.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.ToList());
        var rows = grouped.Where(kv => kv.Value.Count == 1).ToDictionary(kv => kv.Key, kv => kv.Value[0]);
        var available = new HashSet<string>(); var descendants = new HashSet<string>();
        foreach (var row in rows.Values.Where(r => r.Id.Length > 0))
        {
            var cursor = row.Id; var path = new HashSet<string>(); bool valid = true;
            while (rows.TryGetValue(cursor, out var current))
            {
                if (current.Unavailable || !path.Add(cursor) || path.Count > ProjectOrganization.MaximumDepth + 1) { valid = false; break; }
                var parent = current.ParentId;
                if (string.IsNullOrEmpty(parent)) break;
                if (grouped.ContainsKey(parent) && !rows.ContainsKey(parent)) { valid = false; break; }
                cursor = parent;
            }
            if (valid) { available.Add(row.Id); if (path.Contains(target)) descendants.Add(row.Id); }
        }
        if (!available.Contains(target)) { available.Clear(); descendants.Clear(); }
        return new FilterNameBinding { Field = "project_tree", Value = target, Ids = descendants, AvailableIds = available };
    }
}

/// <summary>Why an assignment actor is not known.</summary>
public enum AssignmentUnknown { Unavailable, Legacy, System, Recurrence, Unsupported, Stale, Ambiguous, DeletedActor, Pending }

/// <summary>Resolution of "who assigned this task".</summary>
public sealed record AssignmentResolution(string Kind, string Actor = "", string Event = "", DateTimeOffset? RecordedAt = null, AssignmentUnknown? Reason = null)
{
    /// <summary>Task has no assignee.</summary>
    public static readonly AssignmentResolution Unassigned = new("unassigned");
    /// <summary>An actor is proven.</summary>
    public static AssignmentResolution Known(string actor, string ev, DateTimeOffset at) => new("known", actor, ev, at);
    /// <summary>The actor is not proven.</summary>
    public static AssignmentResolution Unknown(AssignmentUnknown reason) => new("unknown", Reason: reason);
}

/// <summary>Server-confirmed current assignment history (<c>task_assignment_provenance</c>); root tasks only.</summary>
public sealed class AssignmentCatalog
{
    /// <summary>All-zero legacy task generation.</summary>
    public const string LegacyGeneration = "00000000-0000-0000-0000-000000000000";
    readonly Dictionary<(string, string, string), List<JsonObject>>? _rows;
    readonly string? _localAccount;
    readonly List<JsonObject>? _source;
    /// <summary>True when a catalog was loaded.</summary>
    public bool Available => _rows is not null;
    /// <summary>Creates a catalog; null source means unavailable.</summary>
    public AssignmentCatalog(IEnumerable<JsonObject>? source, string? localAccount = null)
    {
        _localAccount = localAccount;
        _source = source?.ToList();
        _rows = _source?.GroupBy(r => (r.StrOr("task_id").ToLowerInvariant(), r.StrOr("task_generation").ToLowerInvariant(), r.StrOr("node_key"))).ToDictionary(g => g.Key, g => g.ToList());
    }
    /// <summary>True when both catalogs hold identical rows.</summary>
    public bool SameAs(AssignmentCatalog other)
    {
        if (_source is null || other._source is null) return _source is null && other._source is null;
        return _localAccount == other._localAccount && _source.Count == other._source.Count && _source.Zip(other._source).All(p => Rec.Same(p.First, p.Second));
    }
    /// <summary>Resolution for a task projected as a root row.</summary>
    public AssignmentResolution Resolution(JsonObject root)
    {
        if (root.Id().StartsWith("subtask:", StringComparison.Ordinal)) return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
        var recipient = root["assigned_to"];
        if (recipient is null || (TaskRow.IsString(recipient) && TaskRow.TextOf(recipient).Length == 0)) return AssignmentResolution.Unassigned;
        if (!TaskRow.IsString(recipient) || !(TaskRow.IsUuid(TaskRow.TextOf(recipient)) || TaskRow.TextOf(recipient) == _localAccount) || !TaskRow.IsUuid(root.Id()))
            return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
        var recipientId = TaskRow.TextOf(recipient);
        string generation;
        if (root["task_generation"] is null) generation = LegacyGeneration;
        else if (TaskRow.IsString(root["task_generation"]) && TaskRow.IsUuid(TaskRow.TextOf(root["task_generation"])) && !string.Equals(TaskRow.TextOf(root["task_generation"]), LegacyGeneration, StringComparison.OrdinalIgnoreCase)) generation = TaskRow.TextOf(root["task_generation"]).ToLowerInvariant();
        else return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
        if (_rows is null) return AssignmentResolution.Unknown(AssignmentUnknown.Unavailable);
        if (!_rows.TryGetValue((root.Id().ToLowerInvariant(), generation, ""), out var candidates) || candidates.Count == 0) return AssignmentResolution.Unknown(AssignmentUnknown.Legacy);
        if (candidates.Count != 1) return AssignmentResolution.Unknown(AssignmentUnknown.Ambiguous);
        var row = candidates[0];
        if (!TaskRow.IsUuid(row.Id()) || !TaskRow.IsUuid(row.StrOr("event_id")) || !TaskRow.IsString(row["node_key"]) || row["node_path"] is not JsonArray enc || !enc.All(TaskRow.IsString))
            return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
        if (!row.Bool("active") || enc.Count != 0 || !string.Equals(row.StrOr("assignee_id"), recipientId, StringComparison.OrdinalIgnoreCase)) return AssignmentResolution.Unknown(AssignmentUnknown.Stale);
        var at = CivilDay.Instant(row.StrOr("assigned_at"));
        switch (row.StrOr("origin"))
        {
            case "local":
                if (_localAccount is null || row.StrOr("scope_account") != _localAccount || row.StrOr("actor_id") != _localAccount || at is null) return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
                return AssignmentResolution.Known(_localAccount, row.StrOr("event_id").ToLowerInvariant(), at.Value);
            case "recorded":
                if (at is null) return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
                if (row["actor_id"] is null) return AssignmentResolution.Unknown(AssignmentUnknown.DeletedActor);
                if (!TaskRow.IsUuid(row.StrOr("actor_id"))) return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
                return AssignmentResolution.Known(row.StrOr("actor_id").ToLowerInvariant(), row.StrOr("event_id").ToLowerInvariant(), at.Value);
            case "legacy": return AssignmentResolution.Unknown(AssignmentUnknown.Legacy);
            case "system": return AssignmentResolution.Unknown(AssignmentUnknown.System);
            case "recurrence": return AssignmentResolution.Unknown(AssignmentUnknown.Recurrence);
            case "unsupported": return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
            case "unassigned": return AssignmentResolution.Unknown(AssignmentUnknown.Stale);
            case "pending": return AssignmentResolution.Unknown(AssignmentUnknown.Pending);
            default: return AssignmentResolution.Unknown(AssignmentUnknown.Unsupported);
        }
    }
}

/// <summary>The catalogs a filter reads (Swift <c>FilterContext</c>).</summary>
public sealed class FilterContext
{
    /// <summary>Project rows.</summary>
    public List<JsonObject> Projects { get; set; } = new();
    /// <summary>Section rows.</summary>
    public List<JsonObject> Sections { get; set; } = new();
    /// <summary>Label rows.</summary>
    public List<JsonObject> Labels { get; set; } = new();
    /// <summary>The signed-in user id; empty when unknown.</summary>
    public string UserId { get; set; } = "";
    /// <summary>Known collaborators (display_name, email, invited_email, project_id).</summary>
    public List<JsonObject> People { get; set; } = new();
    /// <summary>Account date preferences; null means an unsupported document.</summary>
    public FilterDatePreferences? DatePreferences { get; set; } = new();
    /// <summary>project_collaborators rows; null is an unhydrated catalog.</summary>
    public List<JsonObject>? Collaborators { get; set; }
    /// <summary>Assignment provenance catalog.</summary>
    public AssignmentCatalog Assignments { get; set; } = new(null);
    /// <summary>Project references with archive and sharing state.</summary>
    public List<FilterReference> ProjectReferences => FilterReference.Projects(Projects, Collaborators, UserId);
    /// <summary>Section references (with project).</summary>
    public List<FilterReference> SectionReferences => Sections.Select(s => new FilterReference(s.Id(), TaskRow.Name(s), s.StrOr("project_id").Length == 0 ? null : s.StrOr("project_id"))).ToList();
    /// <summary>Label references.</summary>
    public List<FilterReference> LabelReferences => Labels.Select(l => new FilterReference(l.Id(), TaskRow.Name(l))).ToList();

    /// <summary>Accepted names; project scope prevents stale directory matches.</summary>
    public List<FilterReference> PersonReferences
    {
        get
        {
            var result = new List<FilterReference>();
            foreach (var person in People)
            {
                var name = person.StrOr("display_name");
                if (person.Id().Length == 0 || !(person.Id() == UserId || TaskRow.IsUuid(person.Id())) || person.Bool("display_name_is_fallback")
                    || name.Trim().Length == 0 || TaskRow.Scalars(name) > 400 || TaskRow.HasControl(name)) continue;
                var project = person.StrOr("project_id");
                result.Add(new FilterReference(person.Id(), name, project.Length == 0 ? null : project));
            }
            return result;
        }
    }

    List<JsonObject> RowsFor(string field) => field == "project" ? Projects : field == "section" ? Sections : Labels;

    /// <summary>Resolves a typed target to its stored id/keyword.</summary>
    public string Resolve(string field, string value)
    {
        if (field == "assigned_by")
        {
            if (value.ToLowerInvariant() is "me" or "others" or "unknown") return value.ToLowerInvariant();
            if (value.Equals("unassigned", StringComparison.OrdinalIgnoreCase)) throw new FilterFailure("Use Assigned to → Unassigned for tasks without a person assigned.");
            return Resolve("assignee", value).ToLowerInvariant();
        }
        if (field == "assignee")
        {
            var lower = value.ToLowerInvariant();
            if (lower == "me") return "me";
            if (lower is "unassigned" or "others") return lower;
            if (TaskRow.IsUuid(value)) return value;
            var matches = People.Where(p => new[] { p.StrOr("display_name"), p.StrOr("email"), p.StrOr("invited_email") }.Any(s => s.Length > 0 && s.Equals(value, StringComparison.OrdinalIgnoreCase))).ToList();
            var ids = matches.Select(p => p.Id()).Distinct().ToList();
            if (ids.Count != 1 || !(ids[0] == UserId || TaskRow.IsUuid(ids[0])))
                throw new FilterFailure(ids.Count == 0 ? "This collaborator is unavailable. Use their exact display name, email or ID, or refresh the project members." : "More than one collaborator matches this name. Use an email or ID.", ids.Count != 1);
            return ids[0] == UserId ? "me" : ids[0];
        }
        var rows = RowsFor(field);
        var byId = rows.FirstOrDefault(r => string.Equals(r.Id(), value, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId.Id();
        var named = rows.Where(r => TaskRow.Name(r).Equals(value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count != 1) throw new FilterFailure(named.Count == 0 ? $"The {field} “{value}” is unavailable. Choose another target." : $"More than one {field} is named “{value}”. Use its ID.");
        return named[0].Id();
    }

    /// <summary>Display name of a target, or its id when the name is ambiguous or missing.</summary>
    public string Name(string field, string id)
    {
        var rows = RowsFor(field);
        var target = rows.FirstOrDefault(r => r.Id() == id);
        if (target is null) return id;
        return rows.Count(r => TaskRow.Name(r).Equals(TaskRow.Name(target), StringComparison.OrdinalIgnoreCase)) == 1 ? TaskRow.Name(target) : id;
    }
}
