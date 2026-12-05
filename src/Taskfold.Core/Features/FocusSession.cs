using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A user-facing Focus failure (invalid document, bad transition, clock problem).</summary>
public sealed class FocusFailure(string message) : Exception(message);

/// <summary>Focus session status as stored in the <c>status</c> key.</summary>
public enum FocusStatus { Running, Paused, Stopped }

/// <summary>
/// The durable focus clock. UTC milliseconds are the clock; no tick counter is persisted. The synced
/// <c>state</c> document has exactly eight keys (<c>session_id, task_id, duration_seconds, elapsed_ms,
/// started_at_ms, changed_at_ms, running_since_ms, status</c>) and any other shape is rejected.
/// </summary>
public sealed record FocusSession
{
    /// <summary>2101-01-01 UTC in milliseconds.</summary>
    public const long MaximumTimestamp = 4_133_980_800_000;
    static readonly HashSet<string> Keys = ["session_id", "task_id", "duration_seconds", "elapsed_ms", "started_at_ms", "changed_at_ms", "running_since_ms", "status"];

    /// <summary>Lowercase session UUID.</summary>
    public string Id { get; init; } = "";
    /// <summary>Lowercase task UUID.</summary>
    public string TaskId { get; init; } = "";
    /// <summary>Planned length, 60..10800, a whole number of minutes.</summary>
    public int DurationSeconds { get; init; }
    /// <summary>Time already spent, excluding the current running stretch.</summary>
    public long ElapsedMilliseconds { get; init; }
    /// <summary>UTC ms when the session began.</summary>
    public long StartedAt { get; init; }
    /// <summary>UTC ms of the last command (never moves backwards).</summary>
    public long ChangedAt { get; init; }
    /// <summary>UTC ms the current running stretch began; null unless running.</summary>
    public long? RunningSince { get; init; }
    /// <summary>Running, paused or stopped.</summary>
    public FocusStatus Status { get; init; }

    /// <summary>Starts a new running session of 1..180 minutes.</summary>
    public static FocusSession Start(string taskId, int minutes, DateTimeOffset now, string? id = null)
    {
        if (!FeatureSupport.IsUuid(taskId) || minutes is < 1 or > 180 || FeatureSupport.Milliseconds(now) is not { } time)
            throw new FocusFailure("Choose a task and a Focus duration from 1 to 180 minutes.");
        return new FocusSession
        {
            Id = (id ?? Guid.NewGuid().ToString("D")).ToLowerInvariant(), TaskId = taskId.ToLowerInvariant(), DurationSeconds = minutes * 60,
            ElapsedMilliseconds = 0, StartedAt = time, ChangedAt = time, RunningSince = time, Status = FocusStatus.Running,
        };
    }

    /// <summary>Reads a synced <c>state</c> document strictly.</summary>
    public static FocusSession FromDocument(JsonNode? document)
    {
        var invalid = new FocusFailure("This Focus session is invalid or uses a newer format. Refresh before changing it.");
        if (document is not JsonObject row || !row.Select(p => p.Key).ToHashSet().SetEquals(Keys)) throw invalid;
        var session = FeatureSupport.LowerUuid(row.Str("session_id"));
        var task = FeatureSupport.LowerUuid(row.Str("task_id"));
        if (session is null || task is null) throw invalid;
        if (FeatureSupport.StrictInteger(row["duration_seconds"], 60, 10800) is not { } duration || duration % 60 != 0) throw invalid;
        if (FeatureSupport.StrictInteger(row["elapsed_ms"], 0, duration * 1000) is not { } elapsed) throw invalid;
        if (FeatureSupport.StrictInteger(row["started_at_ms"], 0, MaximumTimestamp) is not { } start) throw invalid;
        if (FeatureSupport.StrictInteger(row["changed_at_ms"], start, MaximumTimestamp) is not { } change) throw invalid;
        FocusStatus status;
        switch (row.Str("status"))
        {
            case "running": status = FocusStatus.Running; break;
            case "paused": status = FocusStatus.Paused; break;
            case "stopped": status = FocusStatus.Stopped; break;
            default: throw invalid;
        }
        var run = FeatureSupport.StrictInteger(row["running_since_ms"], start, change);
        if (!((status == FocusStatus.Running && run is not null) || (status != FocusStatus.Running && row["running_since_ms"] is null)))
            throw new FocusFailure("This Focus session has an invalid clock.");
        return new FocusSession
        {
            Id = session, TaskId = task, DurationSeconds = (int)duration, ElapsedMilliseconds = elapsed, StartedAt = start, ChangedAt = change,
            RunningSince = run, Status = status,
        };
    }

    /// <summary>Tries <see cref="FromDocument"/>.</summary>
    public static FocusSession? TryFromDocument(JsonNode? document)
    {
        try { return FromDocument(document); } catch (FocusFailure) { return null; }
    }

    /// <summary>The eight-key <c>state</c> document.</summary>
    public JsonObject Document() => new()
    {
        ["session_id"] = Id, ["task_id"] = TaskId, ["duration_seconds"] = DurationSeconds, ["elapsed_ms"] = ElapsedMilliseconds,
        ["started_at_ms"] = StartedAt, ["changed_at_ms"] = ChangedAt, ["running_since_ms"] = RunningSince is { } r ? JsonValue.Create(r) : null,
        ["status"] = Status switch { FocusStatus.Running => "running", FocusStatus.Paused => "paused", _ => "stopped" },
    };

    /// <summary>Elapsed milliseconds at <paramref name="now"/>, capped at the duration; a clock that moved back adds nothing.</summary>
    public long Elapsed(DateTimeOffset now)
    {
        var limit = DurationSeconds * 1000L;
        if (Status != FocusStatus.Running || RunningSince is not { } run || FeatureSupport.Milliseconds(now) is not { } time) return ElapsedMilliseconds;
        return Math.Min(limit, ElapsedMilliseconds + Math.Max(0, time - run));
    }

    /// <summary>Seconds left (fractional).</summary>
    public double Remaining(DateTimeOffset now) => (DurationSeconds * 1000L - Elapsed(now)) / 1000.0;

    /// <summary>True when no time remains.</summary>
    public bool Finished(DateTimeOffset now) => Remaining(now) == 0;

    /// <summary>When a running session will run out; null otherwise.</summary>
    public DateTimeOffset? EndDate => Status == FocusStatus.Running && RunningSince is { } run
        ? FeatureSupport.FromMilliseconds(run + DurationSeconds * 1000L - ElapsedMilliseconds) : null;

    /// <summary>The paused state. Throws when not running.</summary>
    public FocusSession Paused(DateTimeOffset now)
    {
        if (Status != FocusStatus.Running) throw new FocusFailure("This session is already paused or ended.");
        var elapsed = Elapsed(now);
        return this with { ElapsedMilliseconds = elapsed, ChangedAt = CommandTime(now), RunningSince = null, Status = FocusStatus.Paused };
    }

    /// <summary>The resumed state. Throws unless paused and not finished.</summary>
    public FocusSession Resumed(DateTimeOffset now)
    {
        if (Status != FocusStatus.Paused || Finished(now)) throw new FocusFailure("Start a new session to focus again.");
        var t = CommandTime(now);
        return this with { ChangedAt = t, RunningSince = t, Status = FocusStatus.Running };
    }

    /// <summary>The stopped state. Throws when already stopped.</summary>
    public FocusSession Stopped(DateTimeOffset now)
    {
        if (Status == FocusStatus.Stopped) throw new FocusFailure("This session has already ended.");
        var elapsed = Elapsed(now);
        return this with { ElapsedMilliseconds = elapsed, ChangedAt = CommandTime(now), RunningSince = null, Status = FocusStatus.Stopped };
    }

    /// <summary>Adds minutes (never past 180 in total) to a session that has not ended or run out; progress is kept and a running clock restarts from now.</summary>
    public FocusSession Extended(int minutes, DateTimeOffset now)
    {
        if (Status == FocusStatus.Stopped || Finished(now)) throw new FocusFailure("Start a new session to focus again.");
        if (minutes is < 1 or > 180 || DurationSeconds + minutes * 60 > 10_800) throw new FocusFailure("A Focus session can last at most 180 minutes.");
        var elapsed = Elapsed(now);
        var t = CommandTime(now);
        return this with { ElapsedMilliseconds = elapsed, ChangedAt = t, DurationSeconds = DurationSeconds + minutes * 60, RunningSince = Status == FocusStatus.Running ? t : RunningSince };
    }

    /// <summary>A portable backup is a paused checkpoint, never a timer that starts itself on restore.</summary>
    public FocusSession Checkpoint(DateTimeOffset now) => Status == FocusStatus.Running ? Paused(now) : this;

    long CommandTime(DateTimeOffset date)
    {
        if (FeatureSupport.Milliseconds(date) is not { } t) throw new FocusFailure("Check the device clock before changing this session.");
        return Math.Max(ChangedAt, t);
    }

    /// <summary>Floored Unix milliseconds, or null outside the valid range.</summary>
    public static long? Milliseconds(DateTimeOffset date) => FeatureSupport.Milliseconds(date);

    /// <summary>Strict whole number in range, or null.</summary>
    public static long? Integer(JsonNode? value, long min, long max) => FeatureSupport.StrictInteger(value, min, max);
}

/// <summary>
/// The account-owned <c>focus_sessions</c> "current" slot and its guarded writes. The slot's revision is kept after
/// Stop so a stale start cannot win (ABA). The write goes through RPC <c>taskfold_set_focus_session</c> with
/// <c>_base {revision, action_id}</c> taken from <see cref="Mutation.Baseline"/>; the transport is a seam.
/// </summary>
public static class FocusSessionChange
{
    /// <summary>Table name.</summary>
    public const string Table = "focus_sessions";
    /// <summary>The one row id.</summary>
    public const string RecordId = "current";
    /// <summary>Largest revision (2^53 - 1).</summary>
    public const long MaximumRevision = 9_007_199_254_740_991;

    /// <summary>The never-written slot row (revision 0).</summary>
    public static JsonObject EmptyRow(string account) => new()
    {
        ["id"] = RecordId, ["user_id"] = account, ["revision"] = 0, ["action_id"] = null, ["state"] = null,
    };

    /// <summary>True when the row is this account's well-formed slot.</summary>
    public static bool ValidRow(JsonObject row, string account)
    {
        if (row.Id() != RecordId || account.Length == 0 || !string.Equals(row.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase)) return false;
        if (FeatureSupport.StrictInteger(row["revision"], 0, MaximumRevision) is not { } revision) return false;
        if (revision == 0) return row.IsNull("action_id") && row.IsNull("state");
        return FeatureSupport.IsUuid(row.Str("action_id")) && (row.IsNull("state") || FocusSession.TryFromDocument(row["state"]) is not null);
    }

    /// <summary>The session held in a valid row, or null.</summary>
    public static FocusSession? Session(JsonObject? row, string account)
        => row is not null && ValidRow(row, account) ? FocusSession.TryFromDocument(row["state"]) : null;

    /// <summary>The <c>_base</c> guard: <c>{revision, action_id}</c> of the row (0 and null when there is none).</summary>
    public static JsonObject Baseline(JsonObject? row) => new()
    {
        ["revision"] = Rec.CloneNode(row?["revision"]) ?? 0, ["action_id"] = Rec.CloneNode(row?["action_id"]),
    };

    /// <summary>Builds the guarded write that sets (or with null clears) the session.</summary>
    public static Mutation Make(FocusSession? session, JsonObject? current, string account, string? action = null)
    {
        var refresh = new FocusFailure("Refresh this workspace before changing its Focus session.");
        if (account.Length == 0 || (current is not null && !ValidRow(current, account))) throw refresh;
        if (FeatureSupport.StrictInteger(current?["revision"] ?? JsonValue.Create(0), 0, MaximumRevision - 1) is not { } revision) throw refresh;
        if (session is not null) _ = FocusSession.FromDocument(session.Document());
        var fields = new JsonObject
        {
            ["id"] = RecordId, ["user_id"] = account, ["revision"] = revision + 1,
            ["action_id"] = (action ?? Guid.NewGuid().ToString("D")).ToLowerInvariant(), ["state"] = session?.Document(),
        };
        return new Mutation { Table = Table, RecordId = RecordId, Method = Mutation.Post, Fields = fields, Baseline = Baseline(current) };
    }

    /// <summary>True when the mutation is a well-formed, guarded focus write for this account.</summary>
    public static bool Valid(Mutation mutation, string account)
    {
        if (mutation.Table != Table || mutation.RecordId != RecordId || mutation.Method != Mutation.Post || mutation.InsertOnly) return false;
        var keys = mutation.Fields.Select(p => p.Key).ToHashSet();
        if (!keys.SetEquals(["id", "user_id", "revision", "action_id", "state"])) return false;
        if (mutation.Baseline is not { } b || !b.Select(p => p.Key).ToHashSet().SetEquals(["revision", "action_id"])) return false;
        if (FeatureSupport.StrictInteger(b["revision"], 0, MaximumRevision - 1) is not { } revision) return false;
        if (FeatureSupport.StrictInteger(mutation.Fields["revision"], 0, MaximumRevision) != revision + 1) return false;
        if (revision == 0 ? !b.IsNull("action_id") : !FeatureSupport.IsUuid(b.Str("action_id"))) return false;
        if (Rec.Same(mutation.Fields["action_id"], b["action_id"])) return false;
        return ValidRow(mutation.Fields, account);
    }

    /// <summary>Upserts the write's fields into the snapshot's focus slot (the local replay of a pending write).</summary>
    public static void Apply(Snapshot snapshot, Mutation change)
    {
        var rows = snapshot.Rows(change.Table);
        var row = rows.FirstOrDefault(r => r.Id() == change.RecordId);
        if (row is null) { row = new JsonObject(); rows.Add(row); }
        foreach (var (k, v) in change.Fields) row[k] = v?.DeepClone();
    }
}

/// <summary>
/// A queued focus write the server rejected because the slot moved. Timer commands form one dependent chain;
/// resolving reviews its final state and keeps unrelated edits.
/// </summary>
public sealed class FocusSyncConflict(Mutation mutation, JsonObject remote)
{
    /// <summary>The first conflicting write.</summary>
    public Mutation Mutation { get; } = mutation;
    /// <summary>The server's current slot row.</summary>
    public JsonObject Remote { get; } = remote;

    /// <summary>
    /// "Use synced" (<paramref name="keepLocal"/> false) drops the dependent chain; "Keep this device" replaces it with
    /// one new guarded command carrying the chain's final state. Null when the chain is inconsistent.
    /// </summary>
    public Snapshot? Resolving(Snapshot snapshot, string account, bool keepLocal)
    {
        if (!FocusSessionChange.Valid(Mutation, account) || !FocusSessionChange.ValidRow(Remote, account)) return null;
        var first = snapshot.Pending.FindIndex(m => m.Id == Mutation.Id);
        if (first < 0) return null;
        var chain = snapshot.Pending.Select((m, i) => (m, i)).Where(x => x.i >= first && x.m.Table == FocusSessionChange.Table).ToList();
        if (chain.Count == 0 || !chain.All(x => FocusSessionChange.Valid(x.m, account))) return null;
        for (var i = 1; i < chain.Count; i++)
            if (!Rec.Same(chain[i].m.Baseline, FocusSessionChange.Baseline(chain[i - 1].m.Fields))) return null;
        var result = snapshot.Clone();
        var ids = chain.Select(x => x.m.Id).ToHashSet();
        result.Pending.RemoveAll(m => ids.Contains(m.Id));
        result.Tables[FocusSessionChange.Table] = [Remote.Clone()];
        if (keepLocal)
        {
            var value = chain[^1].m.Fields["state"];
            Mutation change;
            try { change = FocusSessionChange.Make(value is null ? null : FocusSession.FromDocument(value), Remote, account); }
            catch (FocusFailure) { return null; }
            result.Pending.Insert(Math.Min(first, result.Pending.Count), change);
            FocusSessionChange.Apply(result, change);
        }
        return result;
    }
}

/// <summary>
/// The finish alert for a running session (the pure part of Swift <c>FocusFinish</c>): when to alert, what it says,
/// and the signature that ties it to one state, baseline and task completion version. Scheduling is a seam.
/// </summary>
public sealed record FocusFinishEvent(string Id, string Title, string Body, DateTimeOffset Date, string TaskId, string SessionId, string Signature);

/// <summary>Builds <see cref="FocusFinishEvent"/> and validates receipts.</summary>
public static class FocusFinish
{
    /// <summary>Notification identifier prefix.</summary>
    public const string Prefix = "taskfold.f1.";
    /// <summary>Notification category.</summary>
    public const string Category = "taskfold.focus.finished";

    /// <summary>The alert for the running session in <paramref name="row"/>, or null when none applies.</summary>
    public static FocusFinishEvent? Event(JsonObject? row, IEnumerable<JsonObject> tasks, string account, bool available = true, bool conflict = false)
    {
        if (!available || conflict || account.Length == 0 || row is null) return null;
        if (FocusSessionChange.Session(row, account) is not { Status: FocusStatus.Running } session || session.EndDate is not { } end) return null;
        var task = tasks.FirstOrDefault(t => t.Id().ToLowerInvariant() == session.TaskId && MayComplete(t) && !t.Bool("completed"));
        if (task is null) return null;
        var fields = new JsonObject
        {
            ["state"] = session.Document(), ["baseline"] = FocusSessionChange.Baseline(row), ["completion"] = Rec.CloneNode(task["completion_version"]),
        };
        if (task.StrOr("task_generation").Length > 0) fields["task_generation"] = Rec.CloneNode(task["task_generation"]);
        var title = FeatureSupport.Excerpt(task.StrOr("title"), 160, 1000).Text;
        // Calendar triggers resolve to whole seconds; never alert before the timer ends.
        var date = FeatureSupport.FromMilliseconds((long)Math.Ceiling(end.ToUnixTimeMilliseconds() / 1000.0) * 1000);
        return new FocusFinishEvent("focus." + session.Id, "Time well spent", title + "\nYour Focus timer is finished.", date, session.TaskId, session.Id,
            FeatureSupport.Sha256Hex(FeatureSupport.SortedJson(fields)));
    }

    /// <summary>A heading or unsupported row cannot be completed (Swift <c>TaskKind.mayComplete</c>): <c>is_heading</c> must be null or false.</summary>
    public static bool MayComplete(JsonObject row) => row.IsNull("is_heading") || (row["is_heading"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False);
}

/// <summary>What a tapped finish notification carries, validated before it acts.</summary>
public sealed record FocusFinishReceipt(string Account, string Task, string Session, string Signature)
{
    /// <summary>Builds a receipt from notification info; null when malformed.</summary>
    public static FocusFinishReceipt? From(string? account, string? task, string? session, string? signature)
    {
        if (string.IsNullOrEmpty(account) || System.Text.Encoding.UTF8.GetByteCount(account) > 256 || !FeatureSupport.IsUuid(task) || !FeatureSupport.IsUuid(session)) return null;
        if (signature is not { Length: 64 } || !signature.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        return new FocusFinishReceipt(account, task!, session!, signature);
    }

    /// <summary>True when the receipt still matches the current event and the alert time has been reached.</summary>
    public bool Valid(string account, FocusFinishEvent? current, DateTimeOffset now)
        => Account == account && current is not null && current.TaskId == Task && current.SessionId == Session && current.Signature == Signature && current.Date <= now;
}
