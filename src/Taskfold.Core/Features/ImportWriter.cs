using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What <see cref="ImportWriter.Write"/> produced: the mutations of the whole import and its counts.</summary>
public sealed record ImportWrite(List<Mutation> Mutations, int TasksAdded, int SubtasksAdded, int ProjectsAdded);

/// <summary>
/// Turns an <see cref="ImportPlan"/> into the mutations the normal write path sends (Swift <c>ImportWriter</c>). Every imported project and task carries
/// <c>source_metadata</c>, which is how a second run skips what is already there; sections and labels are matched by name. Nothing is written here:
/// the caller queues the mutations (insert only), so a lost reply is safe to retry.
/// </summary>
public static class ImportWriter
{
    /// <summary>What the workspace already holds.</summary>
    public sealed record Existing(IReadOnlyList<JsonObject> Projects, IReadOnlyList<JsonObject> Sections, IReadOnlyList<JsonObject> Labels, IReadOnlyList<JsonObject> Tasks, IReadOnlyList<JsonObject> ViewOrders)
    {
        /// <summary>Reads the tables from a snapshot.</summary>
        public static Existing Of(Snapshot s) => new(s.Rows("projects").ToList(), s.Rows("sections").ToList(), s.Rows("labels").ToList(), s.Rows("tasks").ToList(), s.Rows("view_orders").ToList());
    }

    static string Name(JsonObject r) => r.StrOr("name");

    /// <summary>Keys that an earlier run (or a name match for sections and labels) already brought in.</summary>
    public static HashSet<ImportSourceKey> AlreadyImported(ImportPlan plan, Existing existing)
    {
        var keys = ImportSourceKey.Existing(existing.Projects.Concat(existing.Tasks));
        var projectIds = ProjectMap(existing);
        foreach (var s in plan.Sections)
            if (projectIds.TryGetValue(s.ProjectKey, out var pid) && existing.Sections.Any(x => x.StrOr("project_id") == pid && string.Equals(Name(x), s.Name, StringComparison.OrdinalIgnoreCase))) keys.Add(s.Key);
        var names = existing.Labels.Select(l => Name(l).ToLowerInvariant()).ToHashSet();
        foreach (var l in plan.Labels) if (names.Contains(l.Name.ToLowerInvariant())) keys.Add(l.Key);
        return keys;
    }

    static Dictionary<ImportSourceKey, string> ProjectMap(Existing e)
    {
        var map = new Dictionary<ImportSourceKey, string>();
        foreach (var r in e.Projects.Concat(e.Tasks)) if (ImportSourceKey.FromMetadata(r["source_metadata"]) is { } k) map[k] = r.Id();
        return map;
    }

    /// <summary>Builds the writes for the not-yet-imported part of <paramref name="plan"/>.</summary>
    public static ImportWrite Write(ImportPlan plan, string account, Existing existing, string today, DateTimeOffset now, Func<string>? newId = null)
    {
        var id = newId ?? Rec.NewId;
        var fresh = plan.RemovingImported(AlreadyImported(plan, existing));
        var changes = new List<Mutation>();
        var ids = ProjectMap(existing);
        void Insert(string table, JsonObject row) => changes.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row, InsertOnly = true });

        var labelIds = new Dictionary<string, string>();
        foreach (var l in existing.Labels) labelIds.TryAdd(Name(l).ToLowerInvariant(), l.Id());
        string LabelId(string name)
        {
            var folded = name.ToLowerInvariant();
            if (labelIds.TryGetValue(folded, out var found)) return found;
            var made = id(); labelIds[folded] = made;
            Insert("labels", new JsonObject { ["id"] = made, ["user_id"] = account, ["name"] = name, ["color"] = "#8b5cf6" });
            return made;
        }
        foreach (var l in fresh.Labels) LabelId(l.Name);

        var order = existing.Projects.Select(p => p.Int("order_index")).DefaultIfEmpty(-1).Max() + 1;
        var projectsAdded = 0;
        foreach (var p in fresh.Projects)
        {
            var pid = id(); ids[p.Key] = pid;
            Insert("projects", new JsonObject
            {
                ["id"] = pid, ["user_id"] = account, ["name"] = p.Name, ["color"] = p.Color ?? "#8b5cf6", ["order_index"] = order++, ["description"] = p.Notes, ["is_archived"] = false,
                ["parent_id"] = p.ParentKey is { } pk && ids.TryGetValue(pk, out var parent) ? parent : null, ["source_metadata"] = p.Key.Metadata(),
            });
            projectsAdded++;
        }

        var sectionIds = new Dictionary<ImportSourceKey, string>();
        var sectionOrder = new Dictionary<string, int>();
        foreach (var s in plan.Sections)
        {
            if (!ids.TryGetValue(s.ProjectKey, out var pid)) continue;
            var match = existing.Sections.FirstOrDefault(x => x.StrOr("project_id") == pid && string.Equals(Name(x), s.Name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) { sectionIds[s.Key] = match.Id(); continue; }
            var sid = id(); sectionIds[s.Key] = sid;
            if (!sectionOrder.TryGetValue(pid, out var index)) index = existing.Sections.Where(x => x.StrOr("project_id") == pid).Select(x => x.Int("order_index")).DefaultIfEmpty(-1).Max() + 1;
            sectionOrder[pid] = index + 1;
            Insert("sections", new JsonObject { ["id"] = sid, ["user_id"] = account, ["project_id"] = pid, ["name"] = s.Name, ["order_index"] = index });
        }

        int tasksAdded = 0, subtasksAdded = 0, n = 0;
        var rows = new Dictionary<ImportSourceKey, JsonObject>();
        var childCount = new Dictionary<string, int>();
        foreach (var t in existing.Tasks) if (t.StrOr("parent_id") is { Length: > 0 } pp) childCount[pp] = childCount.GetValueOrDefault(pp) + 1;
        List<string> evening = [], someday = [];
        foreach (var item in fresh.Tasks)
        {
            var tid = id(); ids[item.Key] = tid;
            var created = Stamp(item.CreatedAt, now.AddSeconds(-n++));
            var row = MutationCapture.NewTask(account, time: new FixedTime(DateTimeOffset.Parse(created, CultureInfo.InvariantCulture)));
            row["id"] = tid; row["title"] = item.Title; row["priority"] = item.Priority;
            var notes = item.Notes;
            row["labels"] = new JsonArray(item.Labels.Select(l => (JsonNode?)JsonValue.Create(LabelId(l))).ToArray());
            row["source_metadata"] = item.Key.Metadata();
            if (item.ParentKey is { } parentKey && ids.TryGetValue(parentKey, out var parentId))
            {
                var parentRow = rows.GetValueOrDefault(parentKey) ?? existing.Tasks.FirstOrDefault(x => x.Id() == parentId);
                row["parent_id"] = parentId;
                childCount[parentId] = childCount.GetValueOrDefault(parentId) + 1;
                row["child_order"] = childCount[parentId];
                row["project_id"] = parentRow?["project_id"]?.DeepClone();
                row["section_id"] = parentRow?["section_id"]?.DeepClone();
            }
            else
            {
                if (item.ProjectKey is { } pk2 && ids.TryGetValue(pk2, out var project)) row["project_id"] = project;
                if (item.SectionKey is { } sk && sectionIds.TryGetValue(sk, out var section)) row["section_id"] = section;
            }
            if (item.DueDate is { } day) { row["due_date"] = day; if (item.DueTime is { } time) row["due_time"] = time; }
            if (item.DeadlineDate is { } deadline) row["deadline_date"] = deadline;
            if (item.Recurrence is { } rule)
            {
                row["is_recurring"] = true; row["recurrence_pattern"] = rule.DeepClone();
                if (rule["endDate"] is { } end) row["recurrence_end_date"] = end.DeepClone();
            }
            var specs = new List<JsonNode?>();
            foreach (var r in item.Reminders)
            {
                if (r.BeforeMinutes is { } minutes) { if (item.DueDate is not null) specs.Add(ReminderSpec.Relative(-minutes).Raw.Clone()); }
                else if (r.At is { } at) { if (At(at) is { } when) specs.Add(ReminderSpec.Absolute(when).Raw.Clone()); }
                else if (r.Location is { } place)
                    notes = ImportText.Appending($"{(place.Arriving ? "When I arrive at" : "When I leave")} {place.Title} ({place.Latitude.ToString("0.0000", CultureInfo.InvariantCulture)}, {place.Longitude.ToString("0.0000", CultureInfo.InvariantCulture)})", notes);
            }
            if (specs.Count > 0) row["reminder_specs"] = new JsonArray(specs.Take(ReminderSpec.Maximum).ToArray());
            row["description"] = notes;
            if (item.Completed) { row["completed"] = true; row["completed_at"] = Stamp(item.CompletedAt, now); }
            else if (item.Planning == ImportPlanning.Someday) someday.Add(tid);
            else if (item.Planning == ImportPlanning.Evening) evening.Add(tid);
            rows[item.Key] = row;
            if (item.IsSubtask) subtasksAdded++; else tasksAdded++;
            Insert("tasks", row);
        }

        void PlanningList(string key, List<string> add)
        {
            if (add.Count == 0) return;
            var current = existing.ViewOrders.FirstOrDefault(r => r.Id() == key);
            var kept = Planning.Ids(current, account).Where(x => !add.Contains(x));
            var list = new JsonArray(add.Concat(kept).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            changes.Add(new Mutation { Table = "view_orders", RecordId = key, Method = current is null ? Mutation.Post : Mutation.Patch, Fields = new JsonObject { ["id"] = key, ["user_id"] = account, ["ids"] = list } });
        }
        PlanningList(Planning.SomedayKey, someday);
        PlanningList(Planning.EveningKey(today), evening);
        return new ImportWrite(changes, tasksAdded, subtasksAdded, projectsAdded);
    }

    static string Stamp(string? value, DateTimeOffset fallback)
    {
        if (value is null || ImportText.ValidDay(value) is not { } day) return Wire.Instant(fallback);
        if (value.Length > 10 && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var full)) return Wire.Instant(full);
        return day + "T12:00:00Z";
    }

    static DateTimeOffset? At(ImportDateTime value)
    {
        if (Wire.ParseDay(value.Day) is not { } day) return null;
        var parts = (ImportText.ValidTime(value.Time) ?? "09:00").Split(':');
        var local = new DateTime(day.Year, day.Month, day.Day, int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    sealed class FixedTime(DateTimeOffset at) : TimeProvider { public override DateTimeOffset GetUtcNow() => at; }
}
