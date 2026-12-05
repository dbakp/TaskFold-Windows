using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A project row with its nesting depth in an outline.</summary>
public sealed record ProjectItem(JsonObject Project, int Depth)
{
    /// <summary>Project id.</summary>
    public string Id => Project.Id();
}

/// <summary>The project outline, parent choices and validation of the project editor (Swift <c>ProjectOrganization</c>).</summary>
public static class ProjectTree
{
    /// <summary>
    /// Projects in sidebar order, each under its parent (pre-order). <paramref name="archived"/> picks the archived or the active part.
    /// A project whose parent is not in the same part is shown as a root; cycles never hide rows.
    /// </summary>
    public static List<ProjectItem> Outline(IReadOnlyList<JsonObject> projects, bool archived = false)
    {
        var sorted = OrganizationOrder.Sorted(projects);
        var hidden = ProjectOrganization.ArchivedIds(projects);
        var visible = sorted.Where(r => hidden.Contains(r.Id()) == archived).ToList();
        var ids = visible.Select(r => r.Id()).ToHashSet();
        var grouped = visible.GroupBy(r => r.StrOr("parent_id")).ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<ProjectItem>();
        var seen = new HashSet<string>();
        void Append(JsonObject row, int depth)
        {
            var pending = new Stack<(JsonObject Row, int Depth)>();
            pending.Push((row, depth));
            while (pending.Count > 0)
            {
                var (next, level) = pending.Pop();
                if (!seen.Add(next.Id())) continue;
                result.Add(new ProjectItem(next, level));
                if (grouped.TryGetValue(next.Id(), out var kids))
                    for (var i = kids.Count - 1; i >= 0; i--) pending.Push((kids[i], Math.Min(ProjectOrganization.MaximumDepth, level + 1)));
            }
        }
        foreach (var row in visible.Where(r => !ids.Contains(r.StrOr("parent_id")))) Append(row, 0);
        foreach (var row in visible.Where(r => !seen.Contains(r.Id()))) Append(row, 0);
        return result;
    }

    /// <summary>
    /// Where <paramref name="project"/> may be moved: owned active projects that are not itself or one of its descendants and that keep
    /// the whole branch within <see cref="ProjectOrganization.MaximumDepth"/>. Empty for a project that is unnamed or not owned by <paramref name="account"/>.
    /// </summary>
    public static List<ProjectItem> ParentChoices(JsonObject project, string account, IReadOnlyList<JsonObject> projects)
    {
        var id = project.Id();
        if (id.Length == 0 || project.StrOr("name").Trim().Length == 0 || project.StrOr("user_id") != account) return [];
        var max = ProjectOrganization.MaximumDepth;
        var excluded = ProjectOrganization.Descendants(id, projects);
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in projects.Where(p => p.Id() != id)) rows.TryAdd(p.Id(), p);
        var longest = 0;
        foreach (var start in excluded)
        {
            var cursor = start; var distance = 0; var seen = new HashSet<string>();
            while (cursor != id && rows.TryGetValue(cursor, out var row))
            {
                if (!seen.Add(cursor)) return [];
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (parent != id && !(rows.TryGetValue(parent, out var owner) && owner.StrOr("user_id") == account)) return [];
                distance++;
                if (distance >= max) return [];
                cursor = parent;
            }
            if (cursor == id) longest = Math.Max(longest, distance);
        }
        return Outline(projects).Where(item =>
        {
            if (excluded.Contains(item.Id) || item.Project.StrOr("user_id") != account) return false;
            var cursor = item.Id; var depth = 1; var seen = new HashSet<string>();
            while (rows.TryGetValue(cursor, out var row))
            {
                if (cursor == id || depth + longest >= max || !seen.Add(cursor) || row.StrOr("user_id") != account) return false;
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) return true;
                cursor = parent; depth++;
            }
            return false;
        }).ToList();
    }

    /// <summary>The reason a project may not be saved, or null. Only organization changes (parent, archive) are checked beyond the name.</summary>
    public static string? Validate(JsonObject project, JsonObject? previous, string account, IReadOnlyList<JsonObject> projects)
    {
        if (project.Id().Length == 0 || project.StrOr("name").Trim().Length == 0) return "Give the project a name.";
        var changed = previous is null || previous.StrOr("parent_id") != project.StrOr("parent_id") || previous.Bool("is_archived") != project.Bool("is_archived");
        if (!changed) return null;
        if (project.StrOr("user_id") != account) return "Only the project owner can move or archive it.";
        var proposed = projects.Where(p => p.Id() != project.Id()).Append(project).ToList();
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in proposed) rows.TryAdd(p.Id(), p);
        foreach (var start in ProjectOrganization.Descendants(project.Id(), proposed))
        {
            var current = start; var seen = new HashSet<string>(); var depth = 0;
            while (rows.TryGetValue(current, out var row))
            {
                if (!seen.Add(current)) return "A project cannot be placed inside itself or one of its subprojects.";
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (!rows.TryGetValue(parent, out var next) || next.StrOr("user_id") != project.StrOr("user_id")) return "Choose an available parent project that you own.";
                depth++;
                if (depth >= ProjectOrganization.MaximumDepth) return "Projects can be nested up to 20 levels.";
                current = parent;
            }
        }
        return null;
    }

    /// <summary>
    /// A project's siblings and the reorder commands of the sidebar: moving a project one place up or down among the projects that share its parent.
    /// </summary>
    public sealed class Ordering
    {
        readonly List<JsonObject> _rows;
        readonly Dictionary<string, string> _parents = new();
        readonly Dictionary<string, List<string>> _peers = new();

        /// <summary>Builds the ordering of the active projects.</summary>
        public Ordering(IReadOnlyList<JsonObject> projects)
        {
            _rows = OrganizationOrder.Sorted(projects);
            var items = Outline(projects);
            var visible = items.Select(i => i.Id).ToHashSet();
            foreach (var item in items)
            {
                var parent = item.Project.StrOr("parent_id");
                _parents[item.Id] = visible.Contains(parent) ? parent : "";
            }
            foreach (var group in items.GroupBy(i => _parents[i.Id])) _peers[group.Key] = group.Select(i => i.Id).ToList();
        }

        /// <summary>Ids of the projects sharing the parent of <paramref name="id"/> (itself included), in order; empty when it is not an active project.</summary>
        public List<string> Siblings(string id) => _parents.TryGetValue(id, out var key) && _peers.TryGetValue(key, out var list) ? list : [];

        /// <summary>Whether the project can move one place in the direction (-1 up, 1 down).</summary>
        public bool CanShift(string id, int distance)
        {
            var peers = Siblings(id); var index = peers.IndexOf(id);
            return index >= 0 && index + distance >= 0 && index + distance < peers.Count;
        }

        /// <summary>The full id order of every project after moving <paramref name="id"/> by one place; unchanged order when it is at the edge.</summary>
        public List<string> Shifting(string id, int distance)
        {
            if (distance is not (-1 or 1)) throw new StaleListException();
            var peers = Siblings(id).ToList(); var index = peers.IndexOf(id);
            if (index < 0) throw new StaleListException();
            var next = index + distance;
            if (next < 0 || next >= peers.Count) return _rows.Select(r => r.Id()).ToList();
            (peers[index], peers[next]) = (peers[next], peers[index]);
            var selected = peers.ToHashSet(); var cursor = 0;
            return _rows.Select(r => selected.Contains(r.Id()) ? peers[cursor++] : r.Id()).ToList();
        }

        /// <summary>
        /// Where a drag of <paramref name="dragged"/> over the row of <paramref name="hovered"/> would land among its siblings: the sibling it goes in
        /// front of (null is the end). A row inside a sibling's subtree stands for that sibling. Invalid when the hovered row is not under the dragged project's parent.
        /// </summary>
        public (bool Valid, string? Before) DropBefore(string dragged, string hovered, bool upperHalf)
        {
            if (!_parents.ContainsKey(dragged) || !_parents.ContainsKey(hovered)) return (false, null);
            var peers = Siblings(dragged);
            var current = hovered;
            while (!peers.Contains(current))
            {
                if (!_parents.TryGetValue(current, out var parent) || parent.Length == 0) return (false, null);
                current = parent;
            }
            if (current == dragged) return (true, dragged);
            if (upperHalf) return (true, current);
            var index = peers.IndexOf(current);
            return (true, peers.Skip(index + 1).FirstOrDefault(p => p != dragged));
        }

        /// <summary>The full id order of every project after dropping <paramref name="id"/> in front of its sibling <paramref name="before"/> (null: last among its siblings).</summary>
        public List<string> Moving(string id, string? before)
        {
            var peers = Siblings(id).ToList();
            if (!peers.Contains(id) || (before is not null && !peers.Contains(before))) throw new StaleListException();
            if (before == id) return _rows.Select(r => r.Id()).ToList();
            peers.Remove(id);
            var at = before is null ? -1 : peers.IndexOf(before);
            peers.Insert(at >= 0 ? at : peers.Count, id);
            var selected = peers.ToHashSet(); var cursor = 0;
            return _rows.Select(r => selected.Contains(r.Id()) ? peers[cursor++] : r.Id()).ToList();
        }

        /// <summary>The ORDER write for a drag of a project, or none when it stays where it is.</summary>
        public List<Mutation> Move(string id, string? before) => OrganizationOrder.Order("projects", _rows, Moving(id, before));

        /// <summary>The ORDER write for moving a project, or none at the edge.</summary>
        public List<Mutation> Shift(string id, int distance) => OrganizationOrder.Order("projects", _rows, Shifting(id, distance));
    }
}
