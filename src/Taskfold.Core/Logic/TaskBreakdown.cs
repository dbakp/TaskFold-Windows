using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>User-facing refusal of a task-breakdown command (Swift <c>AppFailure</c>).</summary>
public sealed class BreakdownFailureException(string message) : Exception(message);

/// <summary>
/// Suggestions contain literal titles only. They cannot choose identities, projects, dates, recipients or any other
/// task metadata. (The on-device model engine is not ported; only the validation and binding rules are.)
/// </summary>
public sealed class TaskBreakdownRequest
{
    public const int MaximumSteps = 12;
    public const int MaximumGoalBytes = 2_000;
    /// <summary>Swift <c>TaskTree.maximumAncestors</c>.</summary>
    public const int MaximumAncestors = 10;

    public Guid Id { get; } = Guid.NewGuid();
    public WorkspaceBinding Workspace { get; }
    public Guid Session { get; }
    public JsonObject Source { get; }
    public int Depth { get; }

    /// <summary>Opens a request for an unfinished ordinary task with room for subtasks.</summary>
    public TaskBreakdownRequest(WorkspaceBinding workspace, Guid session, JsonObject source, int depth)
    {
        if (workspace.Account.Length == 0 || source.Id().Length == 0 || Row.Completed(source) || !Row.MayComplete(source) || depth < 0 || depth >= MaximumAncestors)
            throw new BreakdownFailureException("Open an unfinished task with room for subtasks first.");
        _ = Goal(Row.Title(source));
        Workspace = workspace; Session = session; Source = source; Depth = depth;
    }

    /// <summary>True when the workspace, session and the exact authored task value are unchanged.</summary>
    public bool Matches(JsonObject current, WorkspaceBinding workspace, Guid session)
        => Workspace == workspace && Session == session && ExactJson(Source, current);

    /// <summary>Trimmed goal text: non-empty, at most 2000 UTF-8 bytes and without NUL.</summary>
    public static string Goal(string input)
    {
        var text = input.Trim();
        if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) > MaximumGoalBytes || text.Contains('\0'))
            throw new BreakdownFailureException("Use a shorter, nonempty task description.");
        return text;
    }

    /// <summary>Validated, trimmed step titles (1..12, one line, distinct ignoring case).</summary>
    public static List<string> Titles(IReadOnlyList<string> input)
    {
        if (input.Count is < 1 or > MaximumSteps) throw new BreakdownFailureException("Choose between 1 and 12 steps.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var value in input)
        {
            var text = value.Trim();
            var bad = text.Length == 0 || new StringInfo(text).LengthInTextElements > 300 || Encoding.UTF8.GetByteCount(text) > 1_200 || text.EnumerateRunes().Any(IsControlOrNewline);
            // Swift keys the set on case-folded text compared with canonical equivalence.
            if (bad || !seen.Add(text.Normalize(NormalizationForm.FormC).ToLowerInvariant().Normalize(NormalizationForm.FormC)))
                throw new BreakdownFailureException("Give each step a short, distinct title on one line.");
            result.Add(text);
        }
        return result;
    }

    static bool IsControlOrNewline(Rune r)
    {
        var v = r.Value;
        if (v is >= 0x0A and <= 0x0D or 0x85 or 0x2028 or 0x2029) return true;
        return Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    /// <summary>The checked titles of the subtasks to add, before anything changes.</summary>
    public List<string> Applying(IReadOnlyList<string> titles, JsonObject current, WorkspaceBinding workspace, Guid session)
    {
        if (!Matches(current, workspace, session))
            throw new BreakdownFailureException("This task or workspace changed. Reopen Suggest steps to review it again.");
        return Titles(titles);
    }

    /// <summary>
    /// Exact authored equality (Swift <c>AuthoredValueComparison.exactJSON</c>): numbers by bit pattern, strings by code
    /// unit (no Unicode normalisation), objects by identical key set.
    /// </summary>
    public static bool ExactJson(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is JsonObject oa && b is JsonObject ob)
        {
            if (oa.Count != ob.Count) return false;
            foreach (var (key, value) in oa)
                if (!ob.TryGetPropertyValue(key, out var other) || !ExactJson(value, other)) return false;
            return true;
        }
        if (a is JsonArray aa && b is JsonArray ab)
        {
            if (aa.Count != ab.Count) return false;
            for (var i = 0; i < aa.Count; i++) if (!ExactJson(aa[i], ab[i])) return false;
            return true;
        }
        if (a is JsonValue va && b is JsonValue vb)
        {
            var ka = va.GetValueKind(); var kb = vb.GetValueKind();
            if (ka != kb) return false;
            switch (ka)
            {
                case System.Text.Json.JsonValueKind.Number:
                    return BitConverter.DoubleToInt64Bits(Row.NumberOf(a) ?? double.NaN) == BitConverter.DoubleToInt64Bits(Row.NumberOf(b) ?? double.NaN);
                case System.Text.Json.JsonValueKind.String:
                    return string.Equals(va.GetValue<string>(), vb.GetValue<string>(), StringComparison.Ordinal);
                default: return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Transient review order only; identities stay with edits and inclusion choices. Moving an old control after a
/// new generation/removal cannot affect another row.
/// </summary>
public static class TaskBreakdownReview
{
    /// <summary>One reviewable step.</summary>
    public sealed class Step(string title)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Title { get; set; } = title;
        public bool Included { get; set; } = true;
    }

    /// <summary>Swaps a step one place up (-1) or down (+1); returns its new index, or null when it cannot move.</summary>
    public static int? Move(Guid id, int offset, List<Step> steps)
    {
        if (offset != -1 && offset != 1) return null;
        var source = steps.FindIndex(s => s.Id == id);
        if (source < 0) return null;
        var target = source + offset;
        if (target < 0 || target >= steps.Count) return null;
        (steps[source], steps[target]) = (steps[target], steps[source]);
        return target;
    }
}

/// <summary>A cancelled or superseded generation can never repopulate a review.</summary>
public sealed class TaskBreakdownSession(TaskBreakdownRequest request)
{
    public TaskBreakdownRequest Request { get; } = request;
    public Guid? Token { get; private set; }
    public bool Closed { get; private set; }

    /// <summary>Starts a generation, null when closed or for another workspace/session.</summary>
    public Guid? Begin(WorkspaceBinding workspace, Guid session)
    {
        if (Closed || Request.Workspace != workspace || Request.Session != session) return null;
        var value = Guid.NewGuid(); Token = value; return value;
    }

    /// <summary>Accepts a result for the current token only; throws when the titles are invalid.</summary>
    public List<string>? Receive(IReadOnlyList<string> titles, Guid token, WorkspaceBinding workspace, Guid session)
    {
        if (Closed || Token != token || Request.Workspace != workspace || Request.Session != session) return null;
        var checkedTitles = TaskBreakdownRequest.Titles(titles);
        Token = null;
        return checkedTitles;
    }

    public void Stop() => Token = null;
    public void Close() { Stop(); Closed = true; }
}
