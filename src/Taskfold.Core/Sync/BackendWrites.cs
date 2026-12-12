using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A shared-comment write, sent through <c>taskfold_write_comment</c>. Comments are never written to the table directly.</summary>
public sealed record CommentWrite(
    string OperationId, string CommentId, string TaskId, string TaskGeneration, string ProjectId,
    long ExpectedRevision, string Body, IReadOnlyList<string>? Mentions = null, bool Delete = false);

public sealed partial class Backend
{
    /// <summary>Tables this client never writes: activity ledgers, assignment history, and shared comments and mentions (RPC only).</summary>
    public static readonly IReadOnlySet<string> ReadOnlyTables = new HashSet<string>
    {
        "task_activity", "task_activity_epoch", "task_node_activity", "task_node_activity_epoch", "task_assignment_provenance",
        "task_comments", "task_mentions",
    };

    static readonly HashSet<string> CompositeKeyTables = ["favorites", "view_preferences", "view_orders", "reminder_preferences"];
    const string InsertOnlyPrefer = "handling=strict,resolution=ignore-duplicates,missing=default,return=representation";
    const string UpsertPrefer = "resolution=merge-duplicates,return=representation";

    static IReadOnlyDictionary<string, string> Prefer(string value) => new Dictionary<string, string> { ["Prefer"] = value };

    JsonObject? ParseRow(string text, string what)
    {
        try { return Rec.Parse(text) as JsonObject; }
        catch (Exception e) when (e is FormatException or JsonException) { throw new BackendException(BackendErrorKind.Rejected, $"The server did not confirm {what}.", inner: e); }
    }

    List<JsonObject> ParseRows(string text)
    {
        try { return Detach(Rec.ParseArray(text)); }
        catch (Exception e) when (e is FormatException or JsonException) { throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable answer.", inner: e); }
    }

    /// <summary>
    /// The object items of a parsed array, detached from it so each can be placed in another container
    /// (a node can have only one parent). Non-object items are dropped.
    /// </summary>
    internal static List<JsonObject> Detach(JsonArray array)
    {
        var rows = new List<JsonObject>(array.Count);
        foreach (var item in array) if (item is JsonObject o) rows.Add(o);
        array.Clear();
        return rows;
    }

    static BackendException Unconfirmed(string message) => new(BackendErrorKind.Unconfirmed, message);

    /// <summary>
    /// Sends one queued write, routed exactly as the Mac client does:
    /// <list type="bullet">
    /// <item>tasks POST: insert-only upsert (<c>on_conflict=id</c>), verified by a read when the server answers with no row;</item>
    /// <item>tasks PATCH: <c>rpc/taskfold_patch_task</c> with a baseline covering every changed key; tasks DELETE: <c>rpc/taskfold_delete_task</c> with the full last-read row;</item>
    /// <item>ORDER: <c>rpc/taskfold_order_organization</c>; focus sessions, productivity goals, templates (PATCH/DELETE), reminder preferences: their RPCs;</item>
    /// <item>favorites, view_preferences, view_orders (and reminder_preferences inserts): upsert with <c>on_conflict=user_id,id</c>; everything else: <c>on_conflict=id</c> upsert, <c>PATCH ?id=eq.</c> or <c>DELETE ?id=eq.</c>.</item>
    /// </list>
    /// Returns the server's row (for ORDER: <c>{"organization_order_rows":[...]}</c>), or null for a delete.
    /// A 401 refreshes the session and retries once. Activity tables and shared comments are rejected.
    /// </summary>
    public async Task<JsonObject?> SendAsync(Mutation change, CancellationToken ct = default)
    {
        if (ReadOnlyTables.Contains(change.Table)) throw BackendException.Invalid(change.Table.StartsWith("task_comments") || change.Table == "task_mentions"
            ? "Comments are written through the comment service, not the table." : "Activity history is read-only.");
        var owner = (Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        // Team completions and batches are sent by the sync engine through the dedicated team clients, never as a generic row write.
        if (change.IsTeamHeader) throw TeamCompletion.Invalid;

        if (TeamTaskEditScope.Of(change) is { } teamScope) return await SendTeamTaskAsync(change, teamScope, owner, ct).ConfigureAwait(false);

        if (change.Table == "tasks")
        {
            change = change.Copy();
            change.Fields.Remove(Outbound.LegacySubtaskColumn);
            change.Baseline?.Remove(Outbound.LegacySubtaskColumn);
        }

        if (change.Method == Mutation.Order) return await SendOrderAsync(change, ct).ConfigureAwait(false);
        if (change.Table == "focus_sessions") return await SendFocusAsync(change, owner, ct).ConfigureAwait(false);
        if (change.Table == "view_preferences" && change.RecordId == "insights" && change.Fields.ContainsKey("productivity_goals"))
            return await SendGoalsAsync(change, owner, ct).ConfigureAwait(false);
        if (change.Table == "project_templates" && change.Method is Mutation.Patch or Mutation.Delete)
            return await SendTemplateEditAsync(change, ct).ConfigureAwait(false);
        if (change.Table == "tasks" && change.Method == Mutation.Patch) return await SendTaskPatchAsync(change, ct).ConfigureAwait(false);
        if (change.Table == "tasks" && change.Method == Mutation.Delete) return await SendTaskDeleteAsync(change, ct).ConfigureAwait(false);
        if (change.Table == "reminder_preferences" && change.Method == Mutation.Post && !change.InsertOnly)
            return await SendReminderPreferenceAsync(change, owner, ct).ConfigureAwait(false);
        return await SendGenericAsync(change, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A write to a task in a team project (Backend.send, <c>teamTaskScope</c>): a field edit goes to <c>rpc/taskfold_edit_team_task {_body}</c>,
    /// create and delete to <c>rpc/taskfold_team_task_lifecycle {_action,_body}</c>. The account and origin in the scope must be this session's.
    /// Returns the confirmed task row, or null when the task is gone.
    /// </summary>
    async Task<JsonObject?> SendTeamTaskAsync(Mutation change, TeamTaskEditScope scope, string owner, CancellationToken ct)
    {
        if (scope.Account != owner || scope.Origin != CloudText.Origin(Config.Url.TrimEnd('/'))) throw new OperationCanceledException("The account or server changed.");
        if (change.Method != Mutation.Patch)
        {
            var action = scope.LifecycleAction(change); var lifecycle = scope.LifecycleBody(change);
            var reply = await PostAsync("/rest/v1/rpc/taskfold_team_task_lifecycle", new JsonObject { ["_action"] = action, ["_body"] = lifecycle }, ct: ct).ConfigureAwait(false);
            return scope.LifecycleSaved(ParseRow(reply, "this team task") ?? throw TeamTaskEditScope.Invalid, change);
        }
        var body = scope.Body(change);
        var text = await PostAsync("/rest/v1/rpc/taskfold_edit_team_task", new JsonObject { ["_body"] = body }, ct: ct, timeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        return scope.Saved(ParseRow(text, "this team task") ?? throw TeamTaskEditScope.Invalid, change);
    }

    async Task<JsonObject?> SendOrderAsync(Mutation change, CancellationToken ct)
    {
        if (!SnapshotSyncExtensions.IsValidOrder(change)) throw BackendException.Invalid("This saved ordering command needs a supported app before syncing.");
        var body = new JsonObject
        {
            ["_table"] = change.Table,
            ["_ids"] = Rec.ArrayOf(change.OrderIds!),
            ["_project"] = change.OrderProject,
            ["_action"] = change.Id.ToLowerInvariant(),
        };
        var text = await PostAsync("/rest/v1/rpc/taskfold_order_organization", body, ct: ct).ConfigureAwait(false);
        return new JsonObject { ["organization_order_rows"] = new JsonArray(ParseRows(text).Select(r => (JsonNode?)r).ToArray()) };
    }

    async Task<JsonObject?> SendFocusAsync(Mutation change, string account, CancellationToken ct)
    {
        const string conflict = "TASKFOLD_FOCUS_CONFLICT: Review this Focus session before replacing synced state.";
        if (!ValidFocus(change, account) || change.Baseline is null)
            throw new BackendException(BackendErrorKind.Conflict, conflict, code: "TASKFOLD_FOCUS_CONFLICT", serverMessage: conflict);
        var body = new JsonObject { ["_base"] = change.Baseline.Clone(), ["_action"] = J.Read(change.Fields, "action_id")?.DeepClone(), ["_state"] = J.Read(change.Fields, "state")?.DeepClone() };
        var text = await PostAsync("/rest/v1/rpc/taskfold_set_focus_session", body, ct: ct).ConfigureAwait(false);
        var saved = ParseRow(text, "this Focus session");
        if (saved is null || !J.Eq(J.Read(saved, "revision"), J.Read(change.Fields, "revision")) || !J.Eq(J.Read(saved, "action_id"), J.Read(change.Fields, "action_id")) || !J.Eq(J.Read(saved, "state"), J.Read(change.Fields, "state")))
            throw Unconfirmed("The server did not confirm this Focus session. It remains saved on this device.");
        return saved;
    }

    /// <summary>Whether a focus-session write has exactly the shape the RPC accepts.</summary>
    public static bool ValidFocus(Mutation change, string account)
    {
        const long max = 9_007_199_254_740_991;
        if (change.Table != "focus_sessions" || change.RecordId != "current" || change.Method != Mutation.Post || change.InsertOnly || change.Baseline is null) return false;
        var fields = change.Fields.Select(k => k.Key).ToHashSet();
        if (!fields.SetEquals(["id", "user_id", "revision", "action_id", "state"]) || !change.Baseline.Select(k => k.Key).ToHashSet().SetEquals(["revision", "action_id"])) return false;
        if (change.Baseline.Long("revision") is not { } baseRevision || baseRevision < 0 || baseRevision >= max) return false;
        if (change.Fields.Long("revision") != baseRevision + 1) return false;
        var baseAction = change.Baseline["action_id"];
        if (baseRevision == 0 ? baseAction is not null : !Guid.TryParse(change.Baseline.Str("action_id"), out _)) return false;
        if (!Guid.TryParse(change.Fields.Str("action_id"), out _) || J.Eq(change.Fields["action_id"], baseAction)) return false;
        return change.Fields.Id() == "current" && string.Equals(change.Fields.Str("user_id"), account, StringComparison.OrdinalIgnoreCase);
    }

    async Task<JsonObject?> SendGoalsAsync(Mutation change, string owner, CancellationToken ct)
    {
        var fields = change.Fields.Select(k => k.Key).ToHashSet();
        if (change.Method is not (Mutation.Post or Mutation.Patch) || !fields.SetEquals(["id", "user_id", "productivity_goals"]) || change.Fields.Str("user_id") != owner
            || change.Baseline is null || change.Baseline.Str("user_id") != owner || !change.Baseline.ContainsKey("productivity_goals"))
            throw BackendException.Invalid("These saved goals need a valid workspace before syncing.");
        var desired = J.Read(change.Fields, "productivity_goals");
        var body = new JsonObject { ["_base"] = J.Read(change.Baseline, "productivity_goals")?.DeepClone(), ["_goals"] = desired?.DeepClone() };
        var text = await PostAsync("/rest/v1/rpc/taskfold_set_productivity_goals", body, ct: ct).ConfigureAwait(false);
        var saved = ParseRow(text, "your goals");
        if (saved is null || saved.Id() != "insights" || !string.Equals(saved.Str("user_id"), owner, StringComparison.OrdinalIgnoreCase) || !J.Eq(J.Read(saved, "productivity_goals"), desired))
            throw Unconfirmed("The server did not confirm your goals. They remain saved on this device.");
        return saved;
    }

    async Task<JsonObject?> SendTemplateEditAsync(Mutation change, CancellationToken ct)
    {
        if (change.Baseline is null || !change.Baseline.ContainsKey("name") || !change.Baseline.ContainsKey("document"))
            throw BackendException.ConflictLocal("Review this older template edit before replacing synced work.");
        var delete = change.Method == Mutation.Delete;
        var body = new JsonObject { ["_id"] = change.RecordId, ["_base"] = change.Baseline.Clone(), ["_changes"] = change.Fields.Clone(), ["_delete"] = delete };
        var text = await PostAsync("/rest/v1/rpc/taskfold_edit_template", body, ct: ct).ConfigureAwait(false);
        if (delete) return null;
        var saved = ParseRow(text, "this template edit");
        if (saved is null || !string.Equals(saved.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase) || !change.Fields.All(f => J.Eq(J.Read(saved, f.Key), f.Value)))
            throw Unconfirmed("The server did not confirm this template edit. It remains saved on this device.");
        return saved;
    }

    async Task<JsonObject?> SendTaskPatchAsync(Mutation change, CancellationToken ct)
    {
        // A missing baseline cannot tell a clear from no change: refuse a blind PATCH.
        if (change.Baseline is null || !change.Fields.All(f => change.Baseline.ContainsKey(f.Key)))
            throw BackendException.ConflictLocal("This older queued edit needs review before replacing synced values.");
        if (TaskCompletionRevision.Touches(change.Fields) && !(change.Baseline["completion_version"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && change.Baseline.Long("completion_version") is >= 0))
            throw BackendException.ConflictLocal("Review this older completion before replacing synced state.");
        var body = new JsonObject { ["_id"] = change.RecordId, ["_base"] = change.Baseline.Clone(), ["_changes"] = change.Fields.Clone() };
        // A fenced assignment (assigned_to next to a no-op project_id, baseline with task_generation) goes to the scoped RPC, as on the Mac.
        var scoped = ProjectCollaboration.IsScoped(change);
        var text = await PostAsync(scoped ? "/rest/v1/rpc/taskfold_assign_task_scoped" : "/rest/v1/rpc/taskfold_patch_task", body, ct: ct).ConfigureAwait(false);
        var saved = ParseRow(text, "this edit");
        if (saved is null || !string.Equals(saved.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase))
            throw Unconfirmed("The server did not confirm this edit. Your change is saved on this device.");
        if (scoped && (!ProjectCollaboration.PermitsScope(change, saved) || !ProjectCollaboration.SameIdentity(saved["assigned_to"], change.Fields["assigned_to"])))
            throw Unconfirmed("The server did not confirm this assignment. Your choice is saved on this device.");
        return saved;
    }

    async Task<JsonObject?> SendTaskDeleteAsync(Mutation change, CancellationToken ct)
    {
        var b = change.Baseline;
        if (b is null || !b.ContainsKey("id") || !b.ContainsKey("user_id") || !b.ContainsKey("title"))
        {
            // An old queue can outlive the task. Only a visible, existing row needs review.
            var text0 = await RequestAsync(HttpMethod.Get, $"/rest/v1/tasks?id=eq.{Escape(change.RecordId)}&select=id", null, true, null, ct).ConfigureAwait(false);
            if (ParseRows(text0).Count == 0) return null;
            throw BackendException.ConflictLocal("Review this older queued deletion before removing a synced task.");
        }
        var text = await PostAsync("/rest/v1/rpc/taskfold_delete_task", new JsonObject { ["_id"] = change.RecordId, ["_base"] = b.Clone() }, ct: ct).ConfigureAwait(false);
        if (!(Rec.Parse(text) is JsonValue v && v.GetValueKind() == JsonValueKind.True))
            throw Unconfirmed("The server did not confirm this deletion. Your change is saved on this device.");
        return null;
    }

    /// <summary>Which reminder preference a write sets: the automatic offset when that key is what changed, else the snooze delay.</summary>
    public static bool IsAutomaticReminder(Mutation change)
    {
        var next = change.Fields.Obj("settings");
        if (next is null || !next.ContainsKey("automatic_before_minutes")) return false;
        var before = change.Baseline?.Obj("settings");
        return before is null || !J.SameOpt(next, before, "automatic_before_minutes");
    }

    async Task<JsonObject?> SendReminderPreferenceAsync(Mutation change, string owner, CancellationToken ct)
    {
        var automatic = IsAutomaticReminder(change);
        var settings = change.Fields.Obj("settings");
        var minutes = settings?.Long(automatic ? "automatic_before_minutes" : "snooze_minutes");
        var valid = minutes is { } m && (automatic ? m is >= -1 and <= 10080 : m is >= 1 and <= 1440);
        if (change.RecordId != "current" || !string.Equals(change.Fields.Str("user_id"), owner, StringComparison.OrdinalIgnoreCase) || !valid)
            throw BackendException.Invalid("This reminder preference needs a supported delay before syncing.");
        var rpc = automatic ? "taskfold_set_automatic_reminder" : "taskfold_set_reminder_snooze";
        var text = await PostAsync("/rest/v1/rpc/" + rpc, new JsonObject { ["_minutes"] = minutes }, ct: ct).ConfigureAwait(false);
        var saved = ParseRow(text, "this reminder preference");
        if (saved is null || saved.Id() != "current" || saved.Obj("settings")?.Long(automatic ? "automatic_before_minutes" : "snooze_minutes") != minutes)
            throw Unconfirmed("The server did not confirm this reminder preference. Your choice is saved on this device.");
        return saved;
    }

    async Task<JsonObject?> SendGenericAsync(Mutation change, CancellationToken ct)
    {
        var guardedTemplate = change.Table == "project_templates" && change.Method == Mutation.Post;
        var insertOnly = change.InsertOnly || guardedTemplate;
        var conflictKey = CompositeKeyTables.Contains(change.Table) ? "user_id,id" : "id";
        var escapedId = Escape(change.RecordId);
        var query = change.Method == Mutation.Post ? "?on_conflict=" + conflictKey : "?id=eq." + escapedId;
        var method = change.Method switch { Mutation.Post => HttpMethod.Post, Mutation.Patch => HttpMethod.Patch, Mutation.Delete => HttpMethod.Delete, _ => throw BackendException.Invalid("Unsupported write method " + change.Method) };
        var prefer = change.Method == Mutation.Post ? (insertOnly ? InsertOnlyPrefer : UpsertPrefer) : "return=representation";
        var text = await RequestAsync(method, $"/rest/v1/{change.Table}{query}", change.Method == Mutation.Delete ? null : change.Fields, true, Prefer(prefer), ct).ConfigureAwait(false);

        var ownerField = change.Fields.Str("user_id");
        if (change.Method == Mutation.Post && insertOnly)
        {
            var rows = ParseRows(text);
            var saved = rows.FirstOrDefault(r => string.Equals(r.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase) && r.Str("user_id") == ownerField);
            if (saved is not null) return saved;
            // A duplicate: ignore-duplicates answers with no row. Check the existing one is ours.
            var owner = Escape(ownerField ?? "");
            if (owner.Length == 0) throw BackendException.Invalid("This new item has no workspace owner.");
            var existing = await RequestAsync(HttpMethod.Get, $"/rest/v1/{change.Table}?id=eq.{escapedId}&user_id=eq.{owner}&select=*", null, true, null, ct).ConfigureAwait(false);
            var found = ParseRows(existing);
            var match = found.FirstOrDefault(r => r.Id() == change.RecordId && r.Str("user_id") == ownerField);
            if (match is null) throw Unconfirmed("The server could not confirm this new item. It remains saved on this device.");
            if (guardedTemplate && (!J.Eq(J.Read(match, "name"), J.Read(change.Fields, "name")) || !J.Eq(J.Read(match, "document"), J.Read(change.Fields, "document"))))
                throw BackendException.ConflictLocal("This template already exists with different saved contents. Review before restoring it.");
            return match;
        }
        if (change.Method != Mutation.Delete)
        {
            var rows = ParseRows(text);
            var saved = rows.FirstOrDefault(r => r.Id() == change.RecordId);
            return saved ?? throw new BackendException(BackendErrorKind.Rejected, "This record is no longer available or you do not have permission to edit it. Your change is saved on this device.");
        }
        return null;
    }

    /// <summary>
    /// Writes or deletes a shared comment: <c>POST rpc/taskfold_write_comment</c>. Returns the server's JSON answer.
    /// The operation id makes a retry idempotent.
    /// </summary>
    public async Task<JsonObject?> WriteCommentAsync(CommentWrite c, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["_operation_id"] = c.OperationId, ["_comment_id"] = c.CommentId, ["_task_id"] = c.TaskId,
            ["_task_generation"] = c.TaskGeneration, ["_project_id"] = c.ProjectId, ["_expected_revision"] = c.ExpectedRevision,
            ["_body"] = c.Body, ["_mentions"] = Rec.ArrayOf(c.Mentions ?? Array.Empty<string>()), ["_delete"] = c.Delete,
        };
        var text = await PostAsync("/rest/v1/rpc/taskfold_write_comment", body, ct: ct).ConfigureAwait(false);
        return ParseRow(text, "this comment");
    }
}
