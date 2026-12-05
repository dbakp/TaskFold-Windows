using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

// Taskfold for AI agents (MCP): the access rules. Port of the Mac's Core/AgentAccess.swift.
//
// Pure value types and functions only: no UI, no pipe, no secret storage, no workspace calls. The platform layer owns the
// per-connection secret, the helper and the mutations. This file decides what a connection may do, what a guard says, what
// the activity log shows and how a change is undone.
//
// One deliberate difference from the Mac: a task's due date is carried as its civil day ("yyyy-MM-dd", "" for none), because
// Windows rows keep a day plus an optional clock time rather than one instant. Everything else matches.

/// <summary>The kind of agent a connection is for; only changes the wording and the copyable setup text.</summary>
public enum AgentKind { ClaudeDesktop, ClaudeCode, Other }

/// <summary>Names of <see cref="AgentKind"/>.</summary>
public static class AgentKinds
{
    /// <summary>The three kinds in the order the connect sheet shows them.</summary>
    public static readonly IReadOnlyList<AgentKind> All = [AgentKind.ClaudeDesktop, AgentKind.ClaudeCode, AgentKind.Other];

    /// <summary>"Claude Desktop", "Claude Code", "Other MCP app".</summary>
    public static string Title(this AgentKind kind) => kind switch
    {
        AgentKind.ClaudeDesktop => "Claude Desktop", AgentKind.ClaudeCode => "Claude Code", _ => "Other MCP app",
    };

    /// <summary>The stored name (the Mac's raw values).</summary>
    public static string Wire(this AgentKind kind) => kind switch { AgentKind.ClaudeDesktop => "claudeDesktop", AgentKind.ClaudeCode => "claudeCode", _ => "other" };

    /// <summary>Reads a stored name; unknown text is <see cref="AgentKind.Other"/>.</summary>
    public static AgentKind Parse(string? text) => text switch { "claudeDesktop" => AgentKind.ClaudeDesktop, "claudeCode" => AgentKind.ClaudeCode, _ => AgentKind.Other };
}

/// <summary>Which projects a connection may see and touch. <see cref="InboxId"/> stands for the Inbox.</summary>
public sealed class AgentProjectLimit : IEquatable<AgentProjectLimit>
{
    /// <summary>The id that stands for the Inbox.</summary>
    public const string InboxId = "inbox";

    /// <summary>Every project.</summary>
    public static readonly AgentProjectLimit All = new(null);

    /// <summary>The listed projects only (<see cref="InboxId"/> for the Inbox).</summary>
    public static AgentProjectLimit Only(IEnumerable<string> ids) => new(new HashSet<string>(ids, StringComparer.Ordinal));

    AgentProjectLimit(HashSet<string>? ids) => Ids = ids;

    /// <summary>The allowed ids, or null for "all projects".</summary>
    public IReadOnlySet<string>? Ids { get; }

    /// <summary>True for "all projects".</summary>
    public bool IsAll => Ids is null;

    /// <summary>Whether a project (null is the Inbox) is allowed.</summary>
    public bool Allows(string? projectId) => Ids is null || Ids.Contains(string.IsNullOrEmpty(projectId) ? InboxId : projectId);

    /// <inheritdoc />
    public bool Equals(AgentProjectLimit? other) => other is not null && (Ids is null ? other.Ids is null : other.Ids is not null && Ids.SetEquals(other.Ids));
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as AgentProjectLimit);
    /// <inheritdoc />
    public override int GetHashCode() => Ids is null ? 1 : Ids.Count;

    /// <summary>The stored form: <c>{"all":true}</c> or <c>{"only":[…]}</c>.</summary>
    public JsonObject ToJson() => Ids is null ? new JsonObject { ["all"] = true } : new JsonObject { ["only"] = Rec.ArrayOf(Ids.OrderBy(x => x, StringComparer.Ordinal)) };

    /// <summary>Reads the stored form; anything unreadable is the narrowest limit (no projects).</summary>
    public static AgentProjectLimit FromJson(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            if (o["all"] is not null) return All;
            if (o["only"] is JsonArray a) return Only(a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0));
        }
        return Only([]);
    }
}

/// <summary>One agent connection: who it is and what it may do. Contains no secret.</summary>
public sealed class AgentConnection : IEquatable<AgentConnection>
{
    /// <summary>Scopes an agent can ever hold. Delete is never offered to agents.</summary>
    public static readonly IReadOnlyList<AutomationScope> GrantableScopes = AutomationScopes.All.Where(s => s != AutomationScope.Delete).ToArray();

    /// <summary>New connections start with Read and Add; Change and Complete are opt-in.</summary>
    public static readonly IReadOnlySet<AutomationScope> DefaultScopes = new HashSet<AutomationScope> { AutomationScope.Read, AutomationScope.Create };

    /// <summary>A connection pauses itself after this many unused days.</summary>
    public const int AutoPauseDays = 30;

    /// <summary>No 0, O, 1, I or L, so a code read aloud or copied by eye stays unambiguous.</summary>
    public const string PairingAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    HashSet<AutomationScope> scopes = [];

    /// <summary>Creates a connection. Delete is stripped from <paramref name="scopes"/>.</summary>
    public AgentConnection(string id, string displayName, AgentKind kind, IEnumerable<AutomationScope>? scopes = null, AgentProjectLimit? projectLimit = null,
        bool includeNotes = false, bool includeShared = false, DateTimeOffset createdAt = default, DateTimeOffset? lastUsedAt = null, bool paused = false)
    {
        Id = id;
        Kind = kind;
        DisplayName = CleanName(displayName, kind);
        Scopes = (scopes ?? DefaultScopes).ToHashSet();
        ProjectLimit = projectLimit ?? AgentProjectLimit.All;
        IncludeNotes = includeNotes; IncludeShared = includeShared;
        CreatedAt = createdAt; LastUsedAt = lastUsedAt; Paused = paused;
    }

    /// <summary>Pairing code such as "7Q4-K2M". Not a secret: the secret is kept apart.</summary>
    public string Id { get; }
    /// <summary>The name shown in lists and the log.</summary>
    public string DisplayName { get; set; }
    /// <summary>Which kind of agent.</summary>
    public AgentKind Kind { get; set; }
    /// <summary>What it may do; <see cref="AutomationScope.Delete"/> is removed on every assignment.</summary>
    public IReadOnlySet<AutomationScope> Scopes { get => scopes; set => scopes = value.Where(s => s != AutomationScope.Delete).ToHashSet(); }
    /// <summary>Which projects it may see.</summary>
    public AgentProjectLimit ProjectLimit { get; set; }
    /// <summary>Whether notes are readable and writable.</summary>
    public bool IncludeNotes { get; set; }
    /// <summary>Whether shared projects are included.</summary>
    public bool IncludeShared { get; set; }
    /// <summary>When it was created.</summary>
    public DateTimeOffset CreatedAt { get; }
    /// <summary>When it last made a successful call.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
    /// <summary>Paused connections are refused.</summary>
    public bool Paused { get; set; }

    /// <summary>The key the platform keeps this connection's secret under.</summary>
    public string SecretReference => "taskfold.agent." + Id;

    /// <summary>"Claude" for a Claude connection, otherwise the first word of the name (12 characters at most).</summary>
    public string ShortName
    {
        get
        {
            if (Kind is AgentKind.ClaudeDesktop or AgentKind.ClaudeCode) return "Claude";
            var word = DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Kind.Title();
            return word.Length <= 12 ? word : word[..12];
        }
    }

    /// <summary>Scopes in the order the pills read.</summary>
    public IReadOnlyList<AutomationScope> OrderedScopes => GrantableScopes.Where(scopes.Contains).ToList();

    static string CleanName(string name, AgentKind kind)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return kind.Title();
        return string.Concat(trimmed.EnumerateRunes().Take(80).Select(r => r.ToString()));
    }

    /// <summary>A connection with a generated pairing code and the default scopes.</summary>
    public static AgentConnection New(string name, AgentKind kind, DateTimeOffset now, Func<int, int>? random = null)
        => new(MakePairingCode(random), name, kind, createdAt: now);

    /// <summary>A pairing code like "7Q4-K2M". <paramref name="random"/> returns a number below its argument.</summary>
    public static string MakePairingCode(Func<int, int>? random = null)
    {
        random ??= RandomNumberGenerator.GetInt32;
        string Chunk() => new(Enumerable.Range(0, 3).Select(_ => PairingAlphabet[random(PairingAlphabet.Length)]).ToArray());
        return Chunk() + "-" + Chunk();
    }

    /// <summary>"7q4k2m" and " 7q4-k2m " both become "7Q4-K2M"; null when the text is not a code.</summary>
    public static string? NormalizedPairingCode(string? text)
    {
        if (text is null) return null;
        var letters = new string(text.ToUpperInvariant().Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());
        if (letters.Length != 6 || !letters.All(c => PairingAlphabet.Contains(c))) return null;
        return letters[..3] + "-" + letters[3..];
    }

    /// <summary>Pauses itself after 30 unused days (a connection never used counts from creation).</summary>
    public bool ShouldAutoPause(DateTimeOffset now) => !Paused && (now - (LastUsedAt ?? CreatedAt)).TotalSeconds >= AutoPauseDays * 86_400.0;

    /// <summary>Pauses the connection when <see cref="ShouldAutoPause"/> says so.</summary>
    public void ApplyAutoPause(DateTimeOffset now) { if (ShouldAutoPause(now)) Paused = true; }

    /// <summary>Resumes a paused connection and counts it as used now.</summary>
    public void Resume(DateTimeOffset now) { Paused = false; LastUsedAt = now; }

    /// <summary>Records a successful call.</summary>
    public void MarkUsed(DateTimeOffset now) => LastUsedAt = now;

    /// <summary>A copy.</summary>
    public AgentConnection Copy() => new(Id, DisplayName, Kind, scopes, ProjectLimit, IncludeNotes, IncludeShared, CreatedAt, LastUsedAt, Paused);

    /// <summary>The stored form.</summary>
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["displayName"] = DisplayName, ["kind"] = Kind.Wire(),
        ["scopes"] = Rec.ArrayOf(OrderedScopes.Select(AutomationScopes.Wire)),
        ["projectLimit"] = ProjectLimit.ToJson(), ["includeNotes"] = IncludeNotes, ["includeShared"] = IncludeShared,
        ["createdAt"] = Stamp(CreatedAt), ["lastUsedAt"] = LastUsedAt is { } l ? Stamp(l) : null, ["paused"] = Paused,
    };

    /// <summary>Reads the stored form; null when the id is missing.</summary>
    public static AgentConnection? FromJson(JsonObject? o)
    {
        if (o is null || o.Str("id") is not { Length: > 0 } id) return null;
        var scopes = (o.Arr("scopes") ?? []).Select(x => AutomationScopes.Parse(x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)).Where(s => s.HasValue).Select(s => s!.Value);
        return new AgentConnection(id, o.StrOr("displayName"), AgentKinds.Parse(o.Str("kind")), scopes, AgentProjectLimit.FromJson(o["projectLimit"]),
            o.Bool("includeNotes"), o.Bool("includeShared"), ParseStamp(o.Str("createdAt")) ?? DateTimeOffset.UnixEpoch, ParseStamp(o.Str("lastUsedAt")), o.Bool("paused"));
    }

    internal static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    internal static DateTimeOffset? ParseStamp(string? s) => s is not null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    /// <inheritdoc />
    public bool Equals(AgentConnection? other) => other is not null && JsonNode.DeepEquals(ToJson(), other.ToJson());
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as AgentConnection);
    /// <inheritdoc />
    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>The settings under the main switch.</summary>
public sealed record AgentSettings
{
    /// <summary>"Let AI agents use Taskfold on this PC". Off means every call is denied.</summary>
    public bool MainSwitch { get; init; }
    /// <summary>"Ask me before an agent changes more than [10] tasks".</summary>
    public int BulkThreshold { get; init; } = 10;
    /// <summary>"Show ‘added by’ on tasks for [24 hours]".</summary>
    public int AttributionHours { get; init; } = 24;
    /// <summary>"Activity log · Keep [30] days".</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>The stored form.</summary>
    public JsonObject ToJson() => new() { ["mainSwitch"] = MainSwitch, ["bulkThreshold"] = BulkThreshold, ["attributionHours"] = AttributionHours, ["retentionDays"] = RetentionDays };

    /// <summary>Reads the stored form; missing or out-of-range values keep their defaults.</summary>
    public static AgentSettings FromJson(JsonObject? o)
    {
        var d = new AgentSettings();
        if (o is null) return d;
        return new AgentSettings
        {
            MainSwitch = o.Bool("mainSwitch"),
            BulkThreshold = o.Int("bulkThreshold", d.BulkThreshold) is var b && b is >= 0 and <= 10_000 ? b : d.BulkThreshold,
            AttributionHours = o.Int("attributionHours", d.AttributionHours) is var a && a is >= 0 and <= 10_000 ? a : d.AttributionHours,
            RetentionDays = o.Int("retentionDays", d.RetentionDays) is var r && r is >= 0 and <= 3650 ? r : d.RetentionDays,
        };
    }
}

/// <summary>The nine tools agents can call. Delete is never one of them.</summary>
public enum AgentTool { ListTasks, GetTask, ListProjects, AddTasks, UpdateTask, CompleteTask, ReopenTask, GetDay, ProposeSchedule }

/// <summary>Names and scopes of <see cref="AgentTool"/>.</summary>
public static class AgentTools
{
    /// <summary>The most tasks one add, complete or reopen call may carry.</summary>
    public const int MaxAddPerCall = 25;

    /// <summary>The tool name an agent calls.</summary>
    public static string Name(this AgentTool tool) => tool switch
    {
        AgentTool.ListTasks => "list_tasks", AgentTool.GetTask => "get_task", AgentTool.ListProjects => "list_projects", AgentTool.AddTasks => "add_tasks",
        AgentTool.UpdateTask => "update_task", AgentTool.CompleteTask => "complete_task", AgentTool.ReopenTask => "reopen_task",
        AgentTool.GetDay => "get_day", _ => "propose_schedule",
    };

    /// <summary>The tool for a name, or null.</summary>
    public static AgentTool? FromName(string? name) => Enum.GetValues<AgentTool>().Select(t => (AgentTool?)t).FirstOrDefault(t => t!.Value.Name() == name);

    /// <summary>The permission the tool needs.</summary>
    public static AutomationScope RequiredScope(this AgentTool tool) => tool switch
    {
        AgentTool.AddTasks => AutomationScope.Create, AgentTool.UpdateTask => AutomationScope.Update,
        AgentTool.CompleteTask or AgentTool.ReopenTask => AutomationScope.Complete, _ => AutomationScope.Read,
    };

    /// <summary>True for every tool that changes something.</summary>
    public static bool IsWrite(this AgentTool tool) => tool.RequiredScope() != AutomationScope.Read;
}

/// <summary>A project (and optionally a task) a call touches. A null <see cref="ProjectId"/> means the Inbox.</summary>
public sealed record AgentTarget(string? ProjectId = null, bool IsShared = false, string? TaskId = null);

/// <summary>Why a call was denied.</summary>
public enum AgentDenialKind { MainSwitchOff, Paused, ScopeMissing, DeleteUnavailable, ProjectOutsideLimit, SharedProjectExcluded, NothingToAdd, TooManyToAdd }

/// <summary>A denial with the text the agent gets back.</summary>
public readonly record struct AgentDenial(AgentDenialKind Kind, AutomationScope? Scope = null, int Max = 0)
{
    /// <summary>Text the helper returns to the agent as the MCP error.</summary>
    public string Message => Kind switch
    {
        AgentDenialKind.MainSwitchOff => "AI agents are turned off in Taskfold Settings ▸ Agents.",
        AgentDenialKind.Paused => "This connection is paused in Taskfold Settings ▸ Agents.",
        AgentDenialKind.ScopeMissing => $"This connection isn’t allowed to {Verb(Scope ?? AutomationScope.Read)}. Change it in Taskfold Settings ▸ Agents.",
        AgentDenialKind.DeleteUnavailable => "Not available to agents.",
        AgentDenialKind.ProjectOutsideLimit => "That project is outside this connection’s project limit.",
        AgentDenialKind.SharedProjectExcluded => "Shared projects are excluded for this connection.",
        AgentDenialKind.NothingToAdd => "Nothing to add.",
        _ => $"Add at most {Max} tasks per call.",
    };

    static string Verb(AutomationScope scope) => scope switch
    {
        AutomationScope.Read => "read tasks", AutomationScope.Create => "add tasks", AutomationScope.Update => "change tasks",
        AutomationScope.Complete => "complete or reopen tasks", _ => "delete tasks",
    };

    /// <summary>Denial for a missing permission.</summary>
    public static AgentDenial Missing(AutomationScope scope) => new(AgentDenialKind.ScopeMissing, scope);
    /// <summary>Denial for too many tasks.</summary>
    public static AgentDenial TooMany(int max) => new(AgentDenialKind.TooManyToAdd, Max: max);
}

/// <summary>The answer of <see cref="AgentAccess.Check(AgentConnection, AgentTool, IReadOnlyList{AgentTarget}?, int?, AgentSettings)"/>.</summary>
public readonly record struct AgentDecision(AgentDenial? Denial)
{
    /// <summary>Allowed.</summary>
    public static readonly AgentDecision Allowed = new((AgentDenial?)null);
    /// <summary>Denied for a reason.</summary>
    public static AgentDecision Denied(AgentDenial denial) => new(denial);
    /// <summary>True when allowed.</summary>
    public bool IsAllowed => Denial is null;
}

/// <summary>A task as an agent may see it. The platform layer builds these from the rows.</summary>
public sealed record AgentTaskSnapshot(string Id, string Title, string? Notes = null, string? ProjectId = null, bool IsShared = false,
    string? DueDay = null, int? Priority = null, bool IsDone = false)
{
    /// <summary>What a call on this task touches.</summary>
    public AgentTarget Target => new(ProjectId, IsShared, Id);

    /// <summary>The fields an undo can restore, as text so before and after compare exactly.</summary>
    public IReadOnlyDictionary<string, string> FieldValues => new Dictionary<string, string>
    {
        [AgentField.Title.Key()] = Title, [AgentField.Notes.Key()] = Notes ?? "", [AgentField.Due.Key()] = DueDay ?? "",
        [AgentField.Priority.Key()] = Priority?.ToString(CultureInfo.InvariantCulture) ?? "",
        [AgentField.Project.Key()] = string.IsNullOrEmpty(ProjectId) ? AgentProjectLimit.InboxId : ProjectId, [AgentField.Done.Key()] = IsDone ? "1" : "0",
    };
}

/// <summary>A project an agent may be told about.</summary>
public sealed record AgentProjectInfo(string Id, string Name, bool IsShared = false);

/// <summary>Authorisation and redaction.</summary>
public static class AgentAccess
{
    /// <summary>
    /// Whether <paramref name="connection"/> may run <paramref name="tool"/> against <paramref name="targets"/>. For add_tasks the
    /// targets are the destination projects and <paramref name="itemCount"/> is the number of tasks to add.
    /// </summary>
    public static AgentDecision Check(AgentConnection connection, AgentTool tool, IReadOnlyList<AgentTarget>? targets, int? itemCount, AgentSettings settings)
    {
        targets ??= [];
        if (!settings.MainSwitch) return AgentDecision.Denied(new AgentDenial(AgentDenialKind.MainSwitchOff));
        if (connection.Paused) return AgentDecision.Denied(new AgentDenial(AgentDenialKind.Paused));
        var needed = tool.RequiredScope();
        if (!connection.Scopes.Contains(needed) || needed == AutomationScope.Delete) return AgentDecision.Denied(AgentDenial.Missing(needed));
        if (tool == AgentTool.AddTasks)
        {
            var count = itemCount ?? Math.Max(targets.Count, 1);
            if (count < 1) return AgentDecision.Denied(new AgentDenial(AgentDenialKind.NothingToAdd));
            if (count > AgentTools.MaxAddPerCall) return AgentDecision.Denied(AgentDenial.TooMany(AgentTools.MaxAddPerCall));
        }
        foreach (var target in targets)
        {
            if (target.IsShared && !connection.IncludeShared) return AgentDecision.Denied(new AgentDenial(AgentDenialKind.SharedProjectExcluded));
            if (!connection.ProjectLimit.Allows(target.ProjectId)) return AgentDecision.Denied(new AgentDenial(AgentDenialKind.ProjectOutsideLimit));
        }
        return AgentDecision.Allowed;
    }

    /// <summary>Checks without targets or item count.</summary>
    public static AgentDecision Check(AgentConnection connection, AgentTool tool, AgentSettings settings) => Check(connection, tool, null, null, settings);

    /// <summary>Tasks a connection may read: out-of-limit and shared tasks (unless allowed) are removed, notes are stripped unless allowed.</summary>
    public static List<AgentTaskSnapshot> Redact(IEnumerable<AgentTaskSnapshot> tasks, AgentConnection connection)
        => tasks.Select(t => Redact(t, connection)).OfType<AgentTaskSnapshot>().ToList();

    /// <summary>One task as the connection may see it, or null.</summary>
    public static AgentTaskSnapshot? Redact(AgentTaskSnapshot task, AgentConnection connection)
    {
        if (task.IsShared && !connection.IncludeShared) return null;
        if (!connection.ProjectLimit.Allows(task.ProjectId)) return null;
        return connection.IncludeNotes ? task : task with { Notes = null };
    }

    /// <summary>Projects the connection may be told about.</summary>
    public static List<AgentProjectInfo> VisibleProjects(IEnumerable<AgentProjectInfo> projects, AgentConnection connection)
        => projects.Where(p => (!p.IsShared || connection.IncludeShared) && connection.ProjectLimit.Allows(p.Id)).ToList();
}

/// <summary>Whether a change needs the person's go-ahead.</summary>
public readonly record struct AgentGate(bool NeedsConfirmation, int Count = 0)
{
    /// <summary>Go ahead.</summary>
    public static readonly AgentGate Proceed = new(false);
}

/// <summary>Guards on writes.</summary>
public static class AgentGuards
{
    /// <summary>A request that would change more than <paramref name="threshold"/> tasks pauses on an in-app prompt.</summary>
    public static AgentGate BulkGate(int changing, int threshold = 10) => changing > Math.Max(threshold, 1) ? new AgentGate(true, changing) : AgentGate.Proceed;
}

/// <summary>Token bucket: 60 writes a minute per connection, refilled continuously.</summary>
public sealed class AgentRateLimiter
{
    /// <summary>The result of spending writes.</summary>
    public readonly record struct Result(bool Allowed, double RetryAfter = 0)
    {
        /// <summary>Allowed.</summary>
        public static readonly Result Ok = new(true);
        /// <summary>Limited; wait this many seconds (infinity when the request can never fit).</summary>
        public static Result Limited(double retryAfter) => new(false, retryAfter);
    }

    readonly double capacity, perMinute;
    double tokens;
    DateTimeOffset? updatedAt;

    /// <summary>A full bucket.</summary>
    public AgentRateLimiter(int writesPerMinute = 60) { perMinute = Math.Max(writesPerMinute, 1); capacity = perMinute; tokens = perMinute; }

    /// <summary>Spends <paramref name="count"/> writes at <paramref name="now"/>, all or nothing.</summary>
    public Result Consume(int count, DateTimeOffset now)
    {
        Refill(now);
        double need = Math.Max(count, 0);
        if (need > capacity) return Result.Limited(double.PositiveInfinity);
        if (tokens + 1e-9 >= need) { tokens = Math.Max(tokens - need, 0); return Result.Ok; }
        return Result.Limited(Math.Ceiling((need - tokens) / (perMinute / 60)));
    }

    void Refill(DateTimeOffset now)
    {
        if (updatedAt is { } last) tokens = Math.Min(capacity, tokens + Math.Max((now - last).TotalSeconds, 0) * perMinute / 60);
        updatedAt = updatedAt is { } u && u > now ? u : now;
    }
}

/// <summary>One limiter per connection id.</summary>
public sealed class AgentRateLimits
{
    readonly Dictionary<string, AgentRateLimiter> limiters = [];

    /// <summary>Writes per minute for new limiters.</summary>
    public int WritesPerMinute { get; set; } = 60;

    /// <summary>Spends writes for a connection.</summary>
    public AgentRateLimiter.Result Consume(int count, string connectionId, DateTimeOffset now)
    {
        if (!limiters.TryGetValue(connectionId, out var limiter)) limiters[connectionId] = limiter = new AgentRateLimiter(WritesPerMinute);
        return limiter.Consume(count, now);
    }
}

/// <summary>Task fields an agent can change and Undo can restore.</summary>
public enum AgentField { Title, Notes, Due, Priority, Project, Done }

/// <summary>Keys of <see cref="AgentField"/>.</summary>
public static class AgentFields
{
    /// <summary>The stored key.</summary>
    public static string Key(this AgentField field) => field switch
    {
        AgentField.Title => "title", AgentField.Notes => "notes", AgentField.Due => "due", AgentField.Priority => "priority", AgentField.Project => "project", _ => "done",
    };
}

/// <summary>What an agent did.</summary>
public enum AgentActivityKind { Read, Added, Changed, Completed, Reopened }

/// <summary>Helpers on <see cref="AgentActivityKind"/>.</summary>
public static class AgentActivityKinds
{
    /// <summary>True for everything except a read.</summary>
    public static bool IsChange(this AgentActivityKind kind) => kind != AgentActivityKind.Read;
    /// <summary>The stored name.</summary>
    public static string Wire(this AgentActivityKind kind) => kind.ToString().ToLowerInvariant();
    /// <summary>Reads a stored name.</summary>
    public static AgentActivityKind Parse(string? text) => Enum.GetValues<AgentActivityKind>().FirstOrDefault(k => k.Wire() == text);
}

/// <summary>One line of the activity log.</summary>
public sealed class AgentActivityEntry : IEquatable<AgentActivityEntry>
{
    /// <summary>Creates an entry.</summary>
    public AgentActivityEntry(Guid id, string connectionId, string connectionName, DateTimeOffset time, AgentActivityKind kind, string? taskId = null, string? taskTitle = null,
        IReadOnlyDictionary<string, string>? before = null, IReadOnlyDictionary<string, string>? after = null, string? summary = null, DateTimeOffset? undoneAt = null)
    {
        Id = id; ConnectionId = connectionId; ConnectionName = connectionName; Time = time; Kind = kind; TaskId = taskId; TaskTitle = taskTitle;
        Before = before ?? new Dictionary<string, string>(); After = after ?? new Dictionary<string, string>(); Summary = summary; UndoneAt = undoneAt;
    }

    /// <summary>Entry id.</summary>
    public Guid Id { get; }
    /// <summary>The connection's code.</summary>
    public string ConnectionId { get; }
    /// <summary>Short name at the time of the call ("Claude"), kept so the log reads right after a connection is removed.</summary>
    public string ConnectionName { get; }
    /// <summary>When.</summary>
    public DateTimeOffset Time { get; }
    /// <summary>What.</summary>
    public AgentActivityKind Kind { get; }
    /// <summary>The task, if any.</summary>
    public string? TaskId { get; }
    /// <summary>The task's title at the time.</summary>
    public string? TaskTitle { get; }
    /// <summary>Changed fields before (see <see cref="AgentTaskSnapshot.FieldValues"/>). Empty for reads.</summary>
    public IReadOnlyDictionary<string, string> Before { get; }
    /// <summary>Changed fields after.</summary>
    public IReadOnlyDictionary<string, string> After { get; }
    /// <summary>For reads: "Read 42 tasks in Today, Work and Writing".</summary>
    public string? Summary { get; }
    /// <summary>When Undo was used.</summary>
    public DateTimeOffset? UndoneAt { get; set; }

    /// <summary>A read.</summary>
    public static AgentActivityEntry Read(AgentConnection c, DateTimeOffset time, int taskCount, IEnumerable<string> places)
        => new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Read, summary: AgentActivityLog.ReadSummary(taskCount, places));

    /// <summary>A read with a ready-made summary.</summary>
    public static AgentActivityEntry ReadSummaryOnly(AgentConnection c, DateTimeOffset time, string summary)
        => new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Read, summary: summary);

    /// <summary>A task was added.</summary>
    public static AgentActivityEntry Added(AgentConnection c, DateTimeOffset time, AgentTaskSnapshot task)
        => new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Added, task.Id, task.Title, after: task.FieldValues);

    /// <summary>A task was changed; records only the fields that actually differ.</summary>
    public static AgentActivityEntry Changed(AgentConnection c, DateTimeOffset time, AgentTaskSnapshot before, AgentTaskSnapshot after)
    {
        var old = before.FieldValues; var now = after.FieldValues;
        var diff = now.Keys.Where(k => k != AgentField.Done.Key() && old[k] != now[k]).ToHashSet();
        return new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Changed, after.Id, after.Title,
            old.Where(p => diff.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value), now.Where(p => diff.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
    }

    /// <summary>A task was completed.</summary>
    public static AgentActivityEntry Completed(AgentConnection c, DateTimeOffset time, AgentTaskSnapshot task)
        => new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Completed, task.Id, task.Title,
            new Dictionary<string, string> { [AgentField.Done.Key()] = "0" }, new Dictionary<string, string> { [AgentField.Done.Key()] = "1" });

    /// <summary>A task was reopened.</summary>
    public static AgentActivityEntry Reopened(AgentConnection c, DateTimeOffset time, AgentTaskSnapshot task)
        => new(Guid.NewGuid(), c.Id, c.ShortName, time, AgentActivityKind.Reopened, task.Id, task.Title,
            new Dictionary<string, string> { [AgentField.Done.Key()] = "1" }, new Dictionary<string, string> { [AgentField.Done.Key()] = "0" });

    /// <summary>The stored form.</summary>
    public JsonObject ToJson()
    {
        static JsonObject Map(IReadOnlyDictionary<string, string> d) { var o = new JsonObject(); foreach (var (k, v) in d.OrderBy(p => p.Key, StringComparer.Ordinal)) o[k] = v; return o; }
        return new JsonObject
        {
            ["id"] = Id.ToString("D"), ["connectionID"] = ConnectionId, ["connectionName"] = ConnectionName, ["time"] = AgentConnection.Stamp(Time), ["kind"] = Kind.Wire(),
            ["taskID"] = TaskId, ["taskTitle"] = TaskTitle, ["before"] = Map(Before), ["after"] = Map(After), ["summary"] = Summary,
            ["undoneAt"] = UndoneAt is { } u ? AgentConnection.Stamp(u) : null,
        };
    }

    /// <summary>Reads the stored form; null when unreadable.</summary>
    public static AgentActivityEntry? FromJson(JsonObject? o)
    {
        if (o is null || !Guid.TryParse(o.Str("id"), out var id) || AgentConnection.ParseStamp(o.Str("time")) is not { } time) return null;
        static Dictionary<string, string> Map(JsonObject? m) => m is null ? [] : m.Where(p => p.Value is JsonValue v && v.TryGetValue<string>(out _)).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        return new AgentActivityEntry(id, o.StrOr("connectionID"), o.StrOr("connectionName"), time, AgentActivityKinds.Parse(o.Str("kind")), o.Str("taskID"), o.Str("taskTitle"),
            Map(o.Obj("before")), Map(o.Obj("after")), o.Str("summary"), AgentConnection.ParseStamp(o.Str("undoneAt")));
    }

    /// <inheritdoc />
    public bool Equals(AgentActivityEntry? other) => other is not null && JsonNode.DeepEquals(ToJson(), other.ToJson());
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as AgentActivityEntry);
    /// <inheritdoc />
    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>A burst of calls from one connection with gaps under two minutes.</summary>
public sealed record AgentSession(string ConnectionId, IReadOnlyList<AgentActivityEntry> Entries)
{
    /// <summary>Stable id.</summary>
    public string Id => ConnectionId + "@" + Start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    /// <summary>First call.</summary>
    public DateTimeOffset Start => Entries.Count > 0 ? Entries[0].Time : DateTimeOffset.MinValue;
    /// <summary>Last call.</summary>
    public DateTimeOffset End => Entries.Count > 0 ? Entries[^1].Time : DateTimeOffset.MinValue;
    /// <summary>The connection's short name.</summary>
    public string ConnectionName => Entries.Count > 0 ? Entries[^1].ConnectionName : "";
    /// <summary>The writes in the session.</summary>
    public IReadOnlyList<AgentActivityEntry> Changes => Entries.Where(e => e.Kind.IsChange()).ToList();
    /// <summary>Number of writes.</summary>
    public int ChangeCount => Changes.Count;
    /// <summary>One quiet line per read.</summary>
    public IReadOnlyList<string> ReadSummaries => Entries.Where(e => e.Kind == AgentActivityKind.Read && e.Summary is not null).Select(e => e.Summary!).ToList();
}

/// <summary>Who changed a task lately.</summary>
public sealed record AgentAttribution(string ConnectionId, string ShortName, AgentActivityKind Kind, DateTimeOffset Time);

/// <summary>The activity log: every agent call, kept for the retention period.</summary>
public sealed class AgentActivityLog
{
    /// <summary>A gap of this many seconds starts a new session.</summary>
    public const double SessionGap = 120;

    /// <summary>The entries in the order they were added.</summary>
    public List<AgentActivityEntry> Entries { get; } = [];

    /// <summary>A log with entries.</summary>
    public AgentActivityLog(IEnumerable<AgentActivityEntry>? entries = null) { if (entries is not null) Entries.AddRange(entries); }

    /// <summary>Adds an entry.</summary>
    public void Append(AgentActivityEntry entry) => Entries.Add(entry);

    /// <summary>Drops entries older than <paramref name="days"/> (an entry exactly that old is kept).</summary>
    public AgentActivityLog Pruned(DateTimeOffset now, int days = 30)
    {
        var cutoff = now.AddSeconds(-Math.Max(days, 0) * 86_400.0);
        return new AgentActivityLog(Entries.Where(e => e.Time >= cutoff));
    }

    /// <summary>Sessions per connection, newest first.</summary>
    public List<AgentSession> Sessions(double gap = SessionGap)
    {
        var result = new List<AgentSession>();
        foreach (var group in Entries.GroupBy(e => e.ConnectionId))
        {
            var current = new List<AgentActivityEntry>();
            foreach (var entry in group.OrderBy(e => e.Time))
            {
                if (current.Count > 0 && (entry.Time - current[^1].Time).TotalSeconds >= gap) { result.Add(new AgentSession(group.Key, current)); current = []; }
                current.Add(entry);
            }
            if (current.Count > 0) result.Add(new AgentSession(group.Key, current));
        }
        return result.OrderByDescending(s => s.End).ThenByDescending(s => s.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>"Read 42 tasks in Today, Work and Writing".</summary>
    public static string ReadSummary(int count, IEnumerable<string> places)
    {
        var noun = count == 1 ? "task" : "tasks";
        var names = places.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        string list;
        switch (names.Count)
        {
            case 0: return $"Read {count} {noun}";
            case 1: list = names[0]; break;
            default: list = string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1]; break;
        }
        return $"Read {count} {noun} in {list}";
    }

    /// <summary>Tasks that show "added/changed by ‹short name›" in a row: the latest agent write within the window (24 h by default).</summary>
    public Dictionary<string, AgentAttribution> Attributions(DateTimeOffset now, int windowHours = 24)
    {
        var window = Math.Max(windowHours, 0) * 3600.0;
        var result = new Dictionary<string, AgentAttribution>();
        foreach (var entry in Entries.OrderBy(e => e.Time).Where(e => e.Kind.IsChange() && e.UndoneAt is null))
        {
            if (entry.TaskId is not { } id || (now - entry.Time).TotalSeconds > window) continue;
            result[id] = new AgentAttribution(entry.ConnectionId, entry.ConnectionName, entry.Kind, entry.Time);
        }
        return result;
    }

    /// <summary>The entry that created a task: "Added by Claude Desktop · 10:41" in the details view.</summary>
    public AgentActivityEntry? AddedBy(string taskId) => Entries.LastOrDefault(e => e.Kind == AgentActivityKind.Added && e.TaskId == taskId);

    /// <summary>The stored form.</summary>
    public JsonArray ToJson() { var a = new JsonArray(); foreach (var e in Entries) a.Add(e.ToJson()); return a; }

    /// <summary>Reads the stored form; unreadable entries are dropped.</summary>
    public static AgentActivityLog FromJson(JsonArray? array) => new((array ?? []).Select(n => AgentActivityEntry.FromJson(n as JsonObject)).OfType<AgentActivityEntry>());
}

/// <summary>The compensating mutation for a log entry.</summary>
public abstract record AgentUndoAction
{
    /// <summary>The one delete agents ever cause: removing a task the agent itself created.</summary>
    public sealed record DeleteCreatedTask(string TaskId) : AgentUndoAction;
    /// <summary>Put the changed fields back.</summary>
    public sealed record RestoreFields(string TaskId, IReadOnlyDictionary<string, string> Values) : AgentUndoAction;
    /// <summary>Reopen a task the agent completed.</summary>
    public sealed record Reopen(string TaskId) : AgentUndoAction;
    /// <summary>Complete a task the agent reopened.</summary>
    public sealed record Complete(string TaskId) : AgentUndoAction;
}

/// <summary>Whether an entry can be undone.</summary>
public enum AgentUndoState { Available, ChangedSince, TaskGone, AlreadyUndone, NotUndoable }

/// <summary>The answer of <see cref="AgentUndo.Plan"/>.</summary>
public sealed record AgentUndoPlan(AgentUndoState State, AgentUndoAction? Action = null)
{
    /// <summary>True when Undo can run.</summary>
    public bool IsAvailable => State == AgentUndoState.Available;
}

/// <summary>Undo planning for log entries.</summary>
public static class AgentUndo
{
    /// <summary><paramref name="current"/> is the task as it is now (null when it no longer exists).</summary>
    public static AgentUndoPlan Plan(AgentActivityEntry entry, AgentTaskSnapshot? current)
    {
        if (entry.Kind == AgentActivityKind.Read || entry.TaskId is not { } taskId) return new(AgentUndoState.NotUndoable);
        if (entry.UndoneAt is not null) return new(AgentUndoState.AlreadyUndone);
        if (current is null) return new(AgentUndoState.TaskGone);
        if (ChangedSince(entry, current)) return new(AgentUndoState.ChangedSince);
        return entry.Kind switch
        {
            AgentActivityKind.Added => new(AgentUndoState.Available, new AgentUndoAction.DeleteCreatedTask(taskId)),
            AgentActivityKind.Changed => new(AgentUndoState.Available, new AgentUndoAction.RestoreFields(taskId, entry.Before)),
            AgentActivityKind.Completed => new(AgentUndoState.Available, new AgentUndoAction.Reopen(taskId)),
            AgentActivityKind.Reopened => new(AgentUndoState.Available, new AgentUndoAction.Complete(taskId)),
            _ => new(AgentUndoState.NotUndoable),
        };
    }

    /// <summary>True when any field the entry wrote no longer holds the value the agent left.</summary>
    public static bool ChangedSince(AgentActivityEntry entry, AgentTaskSnapshot current)
    {
        var now = current.FieldValues;
        return entry.After.Any(p => !now.TryGetValue(p.Key, out var v) || v != p.Value);
    }

    /// <summary>"Undo All" for a session: newest first, so later changes unwind before earlier ones.</summary>
    public static List<(AgentActivityEntry Entry, AgentUndoPlan Plan)> PlanAll(AgentSession session, IReadOnlyDictionary<string, AgentTaskSnapshot> current)
        => session.Changes.Reverse().Select(e => (e, Plan(e, e.TaskId is { } id && current.TryGetValue(id, out var t) ? t : null))).ToList();
}
