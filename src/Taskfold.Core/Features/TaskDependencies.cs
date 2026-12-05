using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One "task is blocked by blocker" link (both lower-cased).</summary>
public readonly record struct DependencyEdge(string Task, string Blocker);

/// <summary>Why a blocker may not be added.</summary>
public enum DependencyRejection { SelfBlock, Duplicate, TooMany, Cycle, Unavailable }

/// <summary>One row in a task's blockers list.</summary>
/// <param name="Id">The dependency row id, used to remove it.</param>
/// <param name="BlockerId">Lower-cased blocker task id.</param>
/// <param name="Title">The blocker's title, or <see cref="TaskDependencies.HiddenBlockerTitle"/> when unreadable.</param>
/// <param name="Completed">True when the blocker is done.</param>
/// <param name="Readable">False when this reader cannot see the blocker task.</param>
public sealed record BlockerLine(string Id, string BlockerId, string Title, bool Completed, bool Readable);

/// <summary>A subtle row marker for a blocked and/or waiting task, with its complete screen-reader label.</summary>
public sealed record DependencyIndicator(string Symbol, string Label);

/// <summary>
/// "Dependencies lite": a task may be blocked by other tasks and carry a short "Waiting on" note
/// (<c>tasks.waiting_on</c>). Rows of <c>task_dependencies</c> are <c>(id, user_id, task_id, blocked_by_task_id, created_at)</c>.
/// A task is blocked while at least one blocker is an open task this device can read; completed, deleted or unreadable
/// blockers never hide work, and an unreadable blocker is never named.
/// </summary>
public static class TaskDependencies
{
    /// <summary>The table.</summary>
    public const string Table = "task_dependencies";
    /// <summary>Blockers per task (the database enforces the same cap).</summary>
    public const int MaximumBlockers = 10;
    /// <summary>Unicode scalars allowed in a "Waiting on" note.</summary>
    public const int MaximumWaitingOnLength = 140;
    /// <summary>Wording for a blocker the reader cannot see.</summary>
    public const string HiddenBlockerTitle = "a task you can't see";

    /// <summary>The user-facing message for a rejection.</summary>
    public static string Message(this DependencyRejection r) => r switch
    {
        DependencyRejection.SelfBlock => "A task can't block itself.",
        DependencyRejection.Duplicate => "This task already blocks that one.",
        DependencyRejection.TooMany => $"A task can be blocked by at most {MaximumBlockers} tasks.",
        DependencyRejection.Cycle => "That would create a loop: the other task is already waiting on this one.",
        _ => "Dependencies are not available for this task.",
    };

    /// <summary>Lower-cased id.</summary>
    public static string Normalized(string id) => id.ToLowerInvariant();

    /// <summary>Well-formed, non-self rows as edges.</summary>
    public static List<DependencyEdge> Edges(IEnumerable<JsonObject> rows)
    {
        var result = new List<DependencyEdge>();
        foreach (var row in rows)
        {
            var task = Normalized(row.StrOr("task_id")); var blocker = Normalized(row.StrOr("blocked_by_task_id"));
            if (task.Length == 0 || blocker.Length == 0 || task == blocker) continue;
            result.Add(new DependencyEdge(task, blocker));
        }
        return result;
    }

    /// <summary>
    /// The same pair always yields the same row id (SHA-256 of <c>com.taskfold.dependency.v1|task|blocker</c>, first 16 bytes,
    /// version nibble 8, variant bits set), so two devices adding one dependency converge on one row.
    /// </summary>
    public static string Id(string task, string blocker)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("com.taskfold.dependency.v1|" + Normalized(task) + "|" + Normalized(blocker)));
        var b = hash[..16];
        b[6] = (byte)((b[6] & 0x0f) | 0x80); b[8] = (byte)((b[8] & 0x3f) | 0x80);
        var hex = Convert.ToHexString(b).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>True when <paramref name="target"/> can be reached from <paramref name="start"/> by following "is blocked by" edges.</summary>
    public static bool Reaches(string start, string target, IEnumerable<DependencyEdge> edges)
    {
        start = Normalized(start); target = Normalized(target);
        var next = new Dictionary<string, List<string>>();
        foreach (var e in edges) { if (!next.TryGetValue(e.Task, out var l)) next[e.Task] = l = []; l.Add(e.Blocker); }
        var seen = new HashSet<string> { start }; var queue = new List<string> { start };
        while (queue.Count > 0)
        {
            var current = queue[^1]; queue.RemoveAt(queue.Count - 1);
            if (current == target) return true;
            if (next.TryGetValue(current, out var list)) foreach (var b in list) if (seen.Add(b)) queue.Add(b);
        }
        return false;
    }

    /// <summary>Why <paramref name="blocker"/> may not be added to <paramref name="task"/>, or null. Order: unavailable, self, duplicate, cap, cycle.</summary>
    public static DependencyRejection? Rejection(string blocker, string task, IReadOnlyCollection<DependencyEdge> edges)
    {
        task = Normalized(task); blocker = Normalized(blocker);
        if (task.Length == 0 || blocker.Length == 0) return DependencyRejection.Unavailable;
        if (task == blocker) return DependencyRejection.SelfBlock;
        if (edges.Contains(new DependencyEdge(task, blocker))) return DependencyRejection.Duplicate;
        if (edges.Count(e => e.Task == task) >= MaximumBlockers) return DependencyRejection.TooMany;
        // Adding task -> blocker closes a loop exactly when blocker already (transitively) waits on task.
        if (Reaches(blocker, task, edges)) return DependencyRejection.Cycle;
        return null;
    }

    /// <summary>Lower-cased ids of tasks hidden by an open, readable blocker.</summary>
    public static HashSet<string> BlockedTaskIds(IEnumerable<JsonObject> tasks, IReadOnlyCollection<JsonObject> dependencies)
    {
        if (dependencies.Count == 0) return [];
        var open = new HashSet<string>();
        foreach (var t in tasks) if (!t.Bool("completed")) open.Add(Normalized(t.Id()));
        var blocked = new HashSet<string>();
        foreach (var e in Edges(dependencies)) if (open.Contains(e.Blocker)) blocked.Add(e.Task);
        return blocked;
    }

    /// <summary>Today and Upcoming drop blocked tasks unless the viewer chose to show them.</summary>
    public static List<JsonObject> Visible(IEnumerable<JsonObject> rows, ISet<string> blocked, bool showBlocked)
        => showBlocked || blocked.Count == 0 ? rows.ToList() : rows.Where(r => !blocked.Contains(Normalized(r.Id()))).ToList();

    static BlockerLine? Line(JsonObject row, string task, IReadOnlyDictionary<string, JsonObject> byId)
    {
        if (Normalized(row.StrOr("task_id")) != task) return null;
        var blocker = Normalized(row.StrOr("blocked_by_task_id"));
        if (blocker.Length == 0 || blocker == task) return null;
        if (!byId.TryGetValue(blocker, out var found)) return new BlockerLine(row.Id(), blocker, HiddenBlockerTitle, false, false);
        var title = found.StrOr("title").Trim();
        return new BlockerLine(row.Id(), blocker, title.Length == 0 ? "Untitled task" : title, found.Bool("completed"), true);
    }

    static List<BlockerLine> Ordered(IEnumerable<BlockerLine> lines)
        => lines.OrderBy(l => l.Completed ? 1 : 0).ThenBy(l => l.Title.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(l => l.Id, StringComparer.Ordinal).ToList();

    static Dictionary<string, JsonObject> ById(IEnumerable<JsonObject> tasks)
    {
        var d = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) d[Normalized(t.Id())] = t;
        return d;
    }

    /// <summary>The blockers of one task, open first then by title.</summary>
    public static List<BlockerLine> BlockerLines(string task, IEnumerable<JsonObject> dependencies, IEnumerable<JsonObject> tasks)
    {
        task = Normalized(task);
        var byId = ById(tasks);
        return Ordered(dependencies.Select(d => Line(d, task, byId)).OfType<BlockerLine>());
    }

    /// <summary>One pass over the readable tasks and links, shared by the list filter, the row markers and the editor.</summary>
    public sealed class DependencyIndex
    {
        readonly Dictionary<string, List<BlockerLine>> lines = new();
        /// <summary>Lower-cased ids of tasks hidden by an open, readable blocker.</summary>
        public HashSet<string> Blocked { get; } = new();
        /// <summary>An index with nothing in it.</summary>
        public static DependencyIndex Empty => new(new List<JsonObject>(), new List<JsonObject>());

        /// <summary>Builds the index.</summary>
        public DependencyIndex(IEnumerable<JsonObject> tasks, IReadOnlyCollection<JsonObject> dependencies)
        {
            if (dependencies.Count == 0) return;
            var byId = ById(tasks);
            var grouped = new Dictionary<string, List<BlockerLine>>();
            foreach (var row in dependencies)
            {
                var task = Normalized(row.StrOr("task_id"));
                if (Line(row, task, byId) is { } v) { if (!grouped.TryGetValue(task, out var l)) grouped[task] = l = []; l.Add(v); }
            }
            foreach (var (k, v) in grouped)
            {
                lines[k] = Ordered(v);
                if (v.Any(x => x.Readable && !x.Completed)) Blocked.Add(k);
            }
        }

        /// <summary>The blockers of a task.</summary>
        public List<BlockerLine> Lines(string task) => lines.GetValueOrDefault(Normalized(task)) ?? [];
        /// <summary>True when the task is hidden by an open blocker.</summary>
        public bool IsBlocked(string task) => Blocked.Contains(Normalized(task));
    }

    /// <summary>
    /// Open tasks the picker may offer for <paramref name="task"/>: found by the shared task search, minus the task itself,
    /// its current blockers and anything that would be rejected. <paramref name="search"/> and <paramref name="openOrdered"/> are the
    /// seam for the shared task search (Swift <c>IntentTaskSelection</c>); the defaults are faithful ports.
    /// </summary>
    public static List<JsonObject> Candidates(string task, string text, IReadOnlyCollection<JsonObject> tasks, IEnumerable<JsonObject> dependencies, int limit = 20,
        Func<IReadOnlyCollection<JsonObject>, string, int, IEnumerable<JsonObject>>? search = null, Func<IReadOnlyCollection<JsonObject>, IEnumerable<JsonObject>>? openOrdered = null)
    {
        var all = Edges(dependencies);
        IEnumerable<JsonObject> hits = text.Trim().Length == 0
            ? (openOrdered ?? (t => TaskSelection.Ordered(TaskSelection.Open(t))))(tasks)
            : (search ?? TaskSelection.Search)(tasks, text, Math.Max(limit, 1) * 5);
        return hits.Where(h => Rejection(h.Id(), task, all) is null).Take(Math.Max(0, limit)).ToList();
    }

    /// <summary>The short note: whitespace collapsed, empty as null, capped at 140 Unicode scalars.</summary>
    public static string? NormalizedWaitingOn(string text)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0) return null;
        var sb = new StringBuilder(); var count = 0;
        foreach (var rune in collapsed.EnumerateRunes())
        {
            if (count == MaximumWaitingOnLength) break;
            sb.Append(rune.ToString()); count++;
        }
        return sb.ToString();
    }

    /// <summary>A subtle row marker for a blocked and/or waiting task; null when it is neither.</summary>
    public static DependencyIndicator? Indicator(IEnumerable<BlockerLine> openBlockers, string? waitingOn)
    {
        // An unreadable blocker never hides a task, so it is not announced as blocking either.
        var open = openBlockers.Where(b => b.Readable && !b.Completed).ToList();
        var note = waitingOn is null ? null : NormalizedWaitingOn(waitingOn);
        var parts = new List<string>();
        if (open.Count > 0) parts.Add(open.Count == 1 ? $"Blocked by {open[0].Title}" : $"Blocked by {open.Count} tasks");
        if (note is not null) parts.Add($"Waiting on {note}");
        return parts.Count == 0 ? null : new DependencyIndicator(open.Count == 0 ? "hourglass" : "lock", string.Join(". ", parts));
    }

    /// <summary>Builds the <c>task_dependencies</c> insert row for a link (stable id, insert only).</summary>
    public static Mutation Add(string task, string blocker, string account, DateTimeOffset now)
        => new()
        {
            Table = Table, RecordId = Id(task, blocker), Method = Mutation.Post, InsertOnly = true,
            Fields = new JsonObject { ["id"] = Id(task, blocker), ["user_id"] = account, ["task_id"] = Normalized(task), ["blocked_by_task_id"] = Normalized(blocker), ["created_at"] = Wire.Instant(now) },
        };

    /// <summary>Builds the delete for a link.</summary>
    public static Mutation Remove(string task, string blocker)
        => new() { Table = Table, RecordId = Id(task, blocker), Method = Mutation.Delete };
}

/// <summary>Task selection used by pickers (Swift <c>IntentTaskSelection</c>): open ordinary titled tasks, priority/due/title order, word search.</summary>
public static class TaskSelection
{
    /// <summary>Open, ordinary, titled tasks only.</summary>
    public static List<JsonObject> Open(IEnumerable<JsonObject> tasks)
        => tasks.Where(t => FeatureSupport.MayComplete(t) && !t.Bool("completed") && t.Id().Length > 0 && t.StrOr("title").Trim().Length > 0).ToList();

    /// <summary>Priority first, then nearest due date, then title (natural, case-insensitive).</summary>
    public static List<JsonObject> Ordered(IEnumerable<JsonObject> tasks)
    {
        var list = tasks.ToList();
        var indexed = list.Select((t, i) => (t, i)).ToList();
        indexed.Sort((x, y) =>
        {
            var a = x.t; var b = y.t;
            var pa = a.Int("priority", 4); var pb = b.Int("priority", 4);
            if (pa != pb) return pa.CompareTo(pb);
            var da = a.StrOr("due_date"); var db = b.StrOr("due_date");
            if (da != db) return string.CompareOrdinal(da.Length == 0 ? "9999" : da, db.Length == 0 ? "9999" : db);
            var c = LocalizedStandardCompare(a.StrOr("title"), b.StrOr("title"));
            return c != 0 ? c : x.i.CompareTo(y.i);
        });
        return indexed.Select(x => x.t).ToList();
    }

    /// <summary>Finder-like comparison: case and diacritic insensitive, digits compared numerically.</summary>
    public static int LocalizedStandardCompare(string a, string b)
        => string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering);

    /// <summary>Case-, accent- and punctuation-folded search key.</summary>
    public static string Key(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    /// <summary>Open tasks whose title and notes contain every word, in <see cref="Ordered"/> order.</summary>
    public static IEnumerable<JsonObject> Search(IReadOnlyCollection<JsonObject> tasks, string text, int limit = 20)
    {
        var words = Key(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        var hits = Open(tasks).Where(t =>
        {
            var hay = Key(t.StrOr("title") + " " + t.StrOr("description"));
            return words.All(hay.Contains);
        });
        return Ordered(hits).Take(Math.Max(0, limit)).ToList();
    }
}
