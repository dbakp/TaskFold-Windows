using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Raised for user-facing planner refusals (Swift <c>PlannerFailure</c>).</summary>
public sealed class PlannerFailureException(string message) : Exception(message);

/// <summary>A presentation belongs to one workspace incarnation, including an account, other, account switch.</summary>
public sealed record WorkspaceBinding(string Account, Guid Generation)
{
    /// <summary>True when the account is non-empty and both parts equal.</summary>
    public bool Matches(string account, Guid generation) => Account.Length > 0 && Account == account && Generation == generation;
}

/// <summary>How many cards one review batch holds.</summary>
public enum InboxReviewBatch
{
    /// <summary>Five.</summary>
    Five,
    /// <summary>Ten.</summary>
    Ten,
    /// <summary>All.</summary>
    All,
}

/// <summary>Helpers for <see cref="InboxReviewBatch"/>.</summary>
public static class InboxReviewBatchInfo
{
    /// <summary>"5", "10" or "all".</summary>
    public static string RawValue(this InboxReviewBatch b) => b switch { InboxReviewBatch.Five => "5", InboxReviewBatch.Ten => "10", _ => "all" };
    /// <summary>Parses "5", "10", "all".</summary>
    public static InboxReviewBatch? FromRaw(string? s) => s switch { "5" => InboxReviewBatch.Five, "10" => InboxReviewBatch.Ten, "all" => InboxReviewBatch.All, _ => null };
    /// <summary>The card limit, null for all.</summary>
    public static int? Limit(this InboxReviewBatch b) => b switch { InboxReviewBatch.Five => 5, InboxReviewBatch.Ten => 10, _ => null };
}

/// <summary>What the person decided for a card.</summary>
public enum InboxReviewDecision { Kept, Moved, Completed }

/// <summary>
/// IDs are captured once. Removed/completed/moved tasks are never reconstructed from stale cards.
/// The Swift <c>ProductiveTaskReading</c> hierarchy is not ported: callers may pass the already-computed
/// "presentation" rows as <c>reading</c>; by default every supplied task is a candidate.
/// </summary>
public sealed class InboxReviewRequest
{
    public Guid Id { get; } = Guid.NewGuid();
    public WorkspaceBinding Workspace { get; }
    public List<string> Ids { get; }
    public InboxReviewBatch Batch { get; }

    /// <summary>Captures the ranked inbox ids for one batch.</summary>
    public InboxReviewRequest(WorkspaceBinding workspace, IReadOnlyList<JsonObject> tasks, InboxReviewBatch batch = InboxReviewBatch.Five,
        IReadOnlyList<string>? order = null, ISet<string>? excluding = null, IReadOnlyList<JsonObject>? reading = null)
    {
        Workspace = workspace; Batch = batch;
        var seen = new HashSet<string>();
        var inbox = Candidates(tasks, reading).Where(t => seen.Add(t.Id()) && !(excluding?.Contains(t.Id()) ?? false)).ToList();
        var ranked = Arranged(inbox, order ?? Array.Empty<string>());
        Ids = ranked.Take(batch.Limit() ?? ranked.Count).Select(t => t.Id()).ToList();
    }

    /// <summary>Priority bands (P1 first), then the manual order, then source position (Swift <c>DayPlacement.arranged</c>).</summary>
    static List<JsonObject> Arranged(List<JsonObject> tasks, IReadOnlyList<string> ids)
    {
        var ranks = new Dictionary<string, int>();
        for (var i = 0; i < ids.Count; i++) ranks.TryAdd(ids[i], i);
        return tasks.Select((task, position) => (Row: task, Priority: Taskfold.Core.Row.Priority(task), Rank: ranks.TryGetValue(task.Id(), out var r) ? r : ids.Count + position, Position: position))
            .OrderBy(x => x.Priority).ThenBy(x => x.Rank).ThenBy(x => x.Position).Select(x => x.Row).ToList();
    }

    /// <summary>Eligible inbox rows of the presentation (or of the tasks).</summary>
    public static List<JsonObject> Candidates(IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject>? reading = null)
        => (reading ?? tasks).Where(Eligible).ToList();

    /// <summary>An open ordinary task with no project.</summary>
    public static bool Eligible(JsonObject task) => Row.MayComplete(task) && !Row.Completed(task) && task.StrOr("project_id").Length == 0;

    /// <summary>The captured cards still waiting for a decision, from the latest rows.</summary>
    public List<JsonObject> Remaining(IReadOnlyList<JsonObject> tasks, IReadOnlyDictionary<string, InboxReviewDecision> decisions, IReadOnlyList<JsonObject>? reading = null)
    {
        var rows = new Dictionary<string, JsonObject>();
        foreach (var t in Candidates(tasks, reading)) rows.TryAdd(t.Id(), t);
        var result = new List<JsonObject>();
        foreach (var id in Ids)
            if (!decisions.ContainsKey(id) && rows.TryGetValue(id, out var row) && Eligible(row)) result.Add(row);
        return result;
    }

    /// <summary>The live row a card may act on, or null when it moved, completed, was re-completed or the workspace changed.</summary>
    public JsonObject? Actionable(JsonObject shown, IReadOnlyList<JsonObject> tasks, string account, Guid generation)
    {
        if (!Workspace.Matches(account, generation) || !Ids.Contains(shown.Id())) return null;
        var row = Candidates(tasks).FirstOrDefault(t => t.Id() == shown.Id());
        if (row is null || !Eligible(row)) return null;
        if (!Row.SameField(row, shown, "task_generation")) return null;
        if (Row.IntegerOf(row["completion_version"]) != Row.IntegerOf(shown["completion_version"])) return null;
        return row;
    }

    /// <summary>A move changes organization only. Existing dates, estimates, deadlines and reminders survive.</summary>
    public static Mutation Move(JsonObject task, string project)
    {
        var id = task.Id();
        if (id.StartsWith("subtask:", StringComparison.Ordinal) || id.StartsWith("work:", StringComparison.Ordinal) || id.Length == 0)
            throw new PlannerFailureException("Review the containing heading before moving this grouped task.");
        return new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["project_id"] = project, ["section_id"] = null } };
    }
}

/// <summary>A parsed <c>taskfold://review/inbox?account=..&amp;batch=..</c> link.</summary>
public sealed record InboxReviewLink(string Account, InboxReviewBatch Batch)
{
    /// <summary>Strict parse: scheme taskfold, host review, path /inbox, no fragment, exactly the two query items.</summary>
    public static InboxReviewLink? Parse(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != "taskfold" || url.Host != "review" || url.AbsolutePath != "/inbox" || url.Fragment.Length != 0) return null;
        var query = url.Query;
        if (query.Length < 2) return null;
        var items = query[1..].Split('&').Select(p => { var i = p.IndexOf('='); return i < 0 ? (p, (string?)null) : (p[..i], (string?)p[(i + 1)..]); }).ToList();
        if (items.Count != 2 || items.Select(i => i.Item1).Distinct().Count() != 2 || !items.Select(i => i.Item1).ToHashSet().SetEquals(["account", "batch"])) return null;
        var account = items.First(i => i.Item1 == "account").Item2;
        var value = items.First(i => i.Item1 == "batch").Item2;
        if (account is null || value is null) return null;
        account = Uri.UnescapeDataString(account.Replace("+", "%2B"));
        if (account.Length == 0 || new System.Globalization.StringInfo(account).LengthInTextElements > 256) return null;
        return InboxReviewBatchInfo.FromRaw(Uri.UnescapeDataString(value)) is { } batch ? new InboxReviewLink(account, batch) : null;
    }

    /// <summary>Builds the link for an account and batch.</summary>
    public static Uri Build(string account, InboxReviewBatch batch)
        => new($"taskfold://review/inbox?account={Uri.EscapeDataString(account)}&batch={batch.RawValue()}");
}
