using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>
/// Validators for project transfers (the Mac's <c>TeamProjectAdoptionValue</c>). Every refusal carries the one message a person can act on:
/// review the transfer again. Provider files are handled as on the Mac: private copies are prepared first (<see cref="ProjectFilePreparationModel"/>) and
/// only a review that carries the person's file consent can be committed.
/// </summary>
public static class TeamProjectAdoptionValue
{
    public const string InvalidMessage = "Refresh and review this project transfer again.";
    public const string TooLargeMessage = "The project review is too large. Your saved request is unchanged.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    static readonly Regex Stamp = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?Z\z", RegexOptions.CultureInvariant);

    /// <summary>A whole number from 0 to <paramref name="limit"/>; a string, null, fraction, negative or larger value is refused.</summary>
    public static int Count(JsonNode? value, long limit = int.MaxValue)
        => SharedWire.Integer(value) is { } n && n <= limit && n <= int.MaxValue ? (int)n : throw Invalid;

    /// <summary>A non-empty, unique, sorted list of ids with at most <paramref name="limit"/> entries.</summary>
    public static List<string> Ids(JsonNode? value, int limit)
    {
        if (value is not JsonArray a || a.Count == 0 || a.Count > limit) throw Invalid;
        var ids = a.Select(n => TeamOrganizationValue.Id(n)).ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count || !ids.SequenceEqual(ids.OrderBy(i => i, StringComparer.Ordinal))) throw Invalid;
        return ids;
    }

    /// <summary>A UTC instant with a trailing Z and at most six fractional digits.</summary>
    public static DateTimeOffset Date(JsonNode? value)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var s) || !Stamp.IsMatch(s)) throw Invalid;
        return TeamOrganizationValue.Date(value);
    }

    /// <summary>True when the key holds exactly this JSON boolean.</summary>
    internal static bool Is(JsonObject o, string key, bool expected)
        => o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False && jv.GetValue<bool>() == expected;

    internal static bool Flag(JsonObject o, string key, out bool value)
    {
        value = false;
        if (!o.TryGetPropertyValue(key, out var v) || v is not JsonValue jv || jv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = jv.GetValue<bool>();
        return true;
    }

    internal static bool IsNumber(JsonNode? node, long expected) => SharedWire.Integer(node) == expected && node is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    /// <summary>The integer a contents counter holds, or 0 when it is missing (the Mac's <c>JSON.integer</c>).</summary>
    internal static int IntOf(JsonNode? node) => SharedWire.Integer(node) is { } n && n <= int.MaxValue ? (int)n : 0;
}

/// <summary>Who can see the projects once they are in the team (the Mac's <c>TeamProjectVisibility</c>).</summary>
public enum TeamProjectAdoptionVisibility { Team, Private }

public static class TeamProjectAdoptionVisibilities
{
    public static string Wire(this TeamProjectAdoptionVisibility v) => v == TeamProjectAdoptionVisibility.Team ? "team" : "private";
    public static string Title(this TeamProjectAdoptionVisibility v) => v == TeamProjectAdoptionVisibility.Team ? "Team-visible" : "Private";
    public static TeamProjectAdoptionVisibility? Parse(string? wire) => wire switch { "team" => TeamProjectAdoptionVisibility.Team, "private" => TeamProjectAdoptionVisibility.Private, _ => null };
}

/// <summary>What happens to personal connections (email routes, webhooks): the only policy is to pause them.</summary>
public enum TeamProjectConnectionPolicy { Pause }

public static class TeamProjectConnectionPolicies
{
    public static string Wire(this TeamProjectConnectionPolicy p) => "pause";
    public static TeamProjectConnectionPolicy? Parse(string? wire) => wire == "pause" ? TeamProjectConnectionPolicy.Pause : null;
}

/// <summary>The counts a pause would change, which a review must show and the saved request must keep (the Mac's <c>TeamProjectConnectionEffects</c>).</summary>
public sealed class TeamProjectConnectionEffects : IEquatable<TeamProjectConnectionEffects>
{
    public static readonly IReadOnlyList<string> Keys = ["email_routes_paused", "project_webhooks_paused", "pending_webhooks_cancelled", "global_webhooks_excluded", "queued_updates_discarded"];

    public IReadOnlyDictionary<string, int> Values { get; }

    public TeamProjectConnectionEffects(JsonObject raw)
    {
        if (!Keys.ToHashSet().SetEquals(raw.Select(p => p.Key))) throw TeamProjectAdoptionValue.Invalid;
        Values = Keys.ToDictionary(k => k, k => TeamProjectAdoptionValue.Count(raw[k], 100_000));
    }

    public JsonObject Body { get { var o = new JsonObject(); foreach (var k in Keys.OrderBy(k => k, StringComparer.Ordinal)) o[k] = Values[k]; return o; } }

    public bool Equals(TeamProjectConnectionEffects? other) => other is not null && Keys.All(k => Values[k] == other.Values[k]);
    public override bool Equals(object? obj) => Equals(obj as TeamProjectConnectionEffects);
    public override int GetHashCode() => Values["queued_updates_discarded"];
}

/// <summary>
/// The identities of one transfer: which personal project branches go into which team, who can see them and where they sit.
/// The Mac's <c>TeamProjectAdoptionScope</c>. Roots are kept sorted.
/// </summary>
public sealed class TeamProjectAdoptionScope : IEquatable<TeamProjectAdoptionScope>
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public IReadOnlyList<string> Roots { get; }
    public TeamProjectAdoptionVisibility Visibility { get; }
    public string? Folder { get; }
    public string? Parent { get; }

    public TeamProjectAdoptionScope(string account, string origin, string team, IEnumerable<string> roots, TeamProjectAdoptionVisibility visibility, string? folder = null, string? parent = null)
    {
        TeamOrganizationValue.Scope(account, origin);
        var list = roots.ToList();
        if (!TeamValue.IsId(team) || list.Count == 0 || list.Count > 100 || list.Distinct(StringComparer.Ordinal).Count() != list.Count || !list.All(TeamValue.IsId)
            || (folder is not null && !TeamValue.IsId(folder)) || (parent is not null && !TeamValue.IsId(parent)) || (parent is not null && list.Contains(parent))) throw TeamProjectAdoptionValue.Invalid;
        Account = account; Origin = origin; Team = team; Roots = list.OrderBy(i => i, StringComparer.Ordinal).ToList(); Visibility = visibility; Folder = folder; Parent = parent;
    }

    /// <summary>The identity fields every request and every answer must carry.</summary>
    public JsonObject Body => new()
    {
        ["team_id"] = Team, ["roots"] = Rec.ArrayOf(Roots), ["visibility"] = Visibility.Wire(), ["folder_id"] = Folder, ["parent_id"] = Parent,
    };

    public bool Equals(TeamProjectAdoptionScope? other)
        => other is not null && Account == other.Account && Origin == other.Origin && Team == other.Team && Roots.SequenceEqual(other.Roots) && Visibility == other.Visibility && Folder == other.Folder && Parent == other.Parent;
    public override bool Equals(object? obj) => Equals(obj as TeamProjectAdoptionScope);
    public override int GetHashCode() => HashCode.Combine(Account, Team, Roots.Count, Visibility);
}

/// <summary>What happens to one personal collaborator's grant (the Mac's <c>TeamProjectAdoptionChoice</c>): keep it as editor or viewer, or retire it.</summary>
public enum TeamProjectAdoptionChoice { Editor, Viewer, Retire }

public static class TeamProjectAdoptionChoices
{
    public static string Title(this TeamProjectAdoptionChoice c) => c switch { TeamProjectAdoptionChoice.Editor => "Keep as editor", TeamProjectAdoptionChoice.Viewer => "Keep as viewer", _ => "Retire personal access" };
    public static string? Wire(this TeamProjectAdoptionChoice c) => c switch { TeamProjectAdoptionChoice.Editor => "editor", TeamProjectAdoptionChoice.Viewer => "viewer", _ => null };
    public static TeamProjectAdoptionChoice? Parse(string? wire) => wire switch { "editor" => TeamProjectAdoptionChoice.Editor, "viewer" => TeamProjectAdoptionChoice.Viewer, _ => null };
}

/// <summary>One decision about one collaborator of one project. Identities only.</summary>
public sealed record TeamProjectAdoptionDecision
{
    public string Project { get; }
    public string User { get; }
    public TeamProjectAdoptionChoice Choice { get; }
    public string Id => Project + ":" + User;
    public JsonObject Body => new() { ["project_id"] = Project, ["user_id"] = User, ["role"] = Choice.Wire() };

    public TeamProjectAdoptionDecision(string project, string user, TeamProjectAdoptionChoice choice)
    {
        if (!TeamValue.IsId(project) || !TeamValue.IsId(user)) throw TeamProjectAdoptionValue.Invalid;
        Project = project; User = user; Choice = choice;
    }

    public TeamProjectAdoptionDecision(JsonObject raw)
    {
        if (!new HashSet<string> { "project_id", "user_id", "role" }.SetEquals(raw.Select(p => p.Key))) throw TeamProjectAdoptionValue.Invalid;
        TeamProjectAdoptionChoice choice;
        if (raw["role"] is null) choice = TeamProjectAdoptionChoice.Retire;
        else if (TeamProjectAdoptionChoices.Parse(raw.Str("role")) is { } c) choice = c;
        else throw TeamProjectAdoptionValue.Invalid;
        var project = TeamOrganizationValue.Id(raw["project_id"]); var user = TeamOrganizationValue.Id(raw["user_id"]);
        Project = project; User = user; Choice = choice;
    }
}

/// <summary>How published, unfinished and removed recordings are handled (the Mac's <c>TeamProjectRecordingPolicy</c>).</summary>
public enum TeamProjectRecordingPolicy { Published, StopUnfinished, PrivateHistory }

public static class TeamProjectRecordingPolicies
{
    public static string Wire(this TeamProjectRecordingPolicy p) => p switch
    {
        TeamProjectRecordingPolicy.Published => "published_recordings_v1",
        TeamProjectRecordingPolicy.StopUnfinished => "move_published_stop_unfinished_v1",
        _ => "move_recordings_keep_removed_private_v1",
    };
    public static TeamProjectRecordingPolicy? Parse(string? wire) => Enum.GetValues<TeamProjectRecordingPolicy>().Cast<TeamProjectRecordingPolicy?>().FirstOrDefault(p => p!.Value.Wire() == wire);
    public static bool ReviewsUnfinishedCount(this TeamProjectRecordingPolicy p) => p != TeamProjectRecordingPolicy.Published;
}

/// <summary>Counts only: publication identities, captions and provider keys stay on the server.</summary>
public sealed record TeamProjectRecordingInventory
{
    public int Published { get; }
    public int Pending { get; }
    public int Retained { get; }
    public int Unavailable { get; }
    public int Count => Published + Pending + Retained;

    public TeamProjectRecordingInventory(JsonNode? raw)
    {
        if (raw is not JsonObject f || !new HashSet<string> { "protocol", "published", "pending", "retained", "unavailable" }.SetEquals(f.Select(p => p.Key)) || !TeamProjectAdoptionValue.IsNumber(f["protocol"], 1)) throw TeamProjectAdoptionValue.Invalid;
        Published = TeamProjectAdoptionValue.Count(f["published"], 10_000);
        Pending = TeamProjectAdoptionValue.Count(f["pending"], 10_000);
        Retained = TeamProjectAdoptionValue.Count(f["retained"], 10_000);
        Unavailable = TeamProjectAdoptionValue.Count(f["unavailable"], 10_000);
        if (Count > 10_000 || Unavailable > Count) throw TeamProjectAdoptionValue.Invalid;
    }
}

/// <summary>Counts only. File names, object identities and provider paths stay on the server.</summary>
public sealed record TeamProjectFileInventory
{
    public int Stored { get; }
    public int Legacy { get; }
    public int Unavailable { get; }
    public int Count => Stored + Legacy;

    public TeamProjectFileInventory(JsonNode? raw)
    {
        if (raw is not JsonObject f || !new HashSet<string> { "protocol", "stored", "legacy", "unavailable" }.SetEquals(f.Select(p => p.Key)) || !TeamProjectAdoptionValue.IsNumber(f["protocol"], 1)) throw TeamProjectAdoptionValue.Invalid;
        Stored = TeamProjectAdoptionValue.Count(f["stored"], 10_000);
        Legacy = TeamProjectAdoptionValue.Count(f["legacy"], 10_000);
        Unavailable = TeamProjectAdoptionValue.Count(f["unavailable"], 10_000);
        if (Count > 10_000 || Unavailable > Stored) throw TeamProjectAdoptionValue.Invalid;
    }
}

/// <summary>
/// The service's read of what a transfer would bring: the project forest, the personal collaborators, counts and capabilities
/// (the Mac's <c>TeamProjectAdoptionInspection</c>). Everything is validated; a malformed or retargeted answer is refused.
/// </summary>
public sealed class TeamProjectAdoptionInspection : IEquatable<TeamProjectAdoptionInspection>
{
    public sealed record Project(string Id, string Root, string? Parent, int Depth, string? Name, bool Archived, bool Inherited);

    public sealed record Collaborator(string Id, string Project, string? User, string? Email, string Status, bool Eligible)
    {
        public string? DecisionId => Status == "accepted" && User is not null ? Project + ":" + User : null;
    }

    public TeamProjectAdoptionScope Scope { get; }
    public string Token { get; }
    public string TeamName { get; }
    public IReadOnlyList<Project> Projects { get; }
    public IReadOnlyList<Collaborator> Collaborators { get; }
    public JsonObject Contents { get; }
    public bool CommitSupported { get; }
    public bool DestinationArchived { get; }
    public int TeamMembers { get; }
    public bool SupportsConnectionPause { get; }
    public bool ConnectionPauseSupported { get; }
    public bool SupportsChildHistory { get; }
    public bool SupportsChildRecordCustody { get; }
    public int PrivateSubtaskUndoCount { get; }
    public TeamProjectFileInventory? FileInventory { get; }
    /// <summary>The service says it can prepare private copies of the stored files (the Mac's <c>filePreparationSupported</c>). Taken from the service only; no local switch.</summary>
    public bool FilePreparationSupported { get; }
    public TeamProjectRecordingInventory? RecordingInventory { get; }
    public bool RecordingTransferSupported { get; }
    public bool RecordingUnfinishedTransferSupported { get; }
    public bool RecordingPrivateHistoryTransferSupported { get; }
    /// <summary>The raw answer, kept so a review can prove it is still the same inspection.</summary>
    internal JsonObject Raw { get; }

    public override string ToString() => "Private project transfer inspection";

    public TeamProjectRecordingPolicy? SupportedRecordingPolicy
        => RecordingPrivateHistoryTransferSupported ? TeamProjectRecordingPolicy.PrivateHistory
        : RecordingUnfinishedTransferSupported ? TeamProjectRecordingPolicy.StopUnfinished
        : RecordingTransferSupported ? TeamProjectRecordingPolicy.Published : null;

    public bool NeedsRecordingCustody => (RecordingInventory?.Count ?? 0) > 0;
    public bool HasConnections => new[] { "email_routes", "webhooks", "queued_webhook_events" }.Any(k => TeamProjectAdoptionValue.IntOf(Contents[k]) > 0);
    public int InflightUpdates => TeamProjectAdoptionValue.IntOf(Contents["inflight_webhook_events"]);
    public int ProviderFiles => Contents["provider_files"] is { } v ? TeamProjectAdoptionValue.IntOf(v) : 0;
    public int Count(string key) => Contents.Obj("counts") is { } c ? TeamProjectAdoptionValue.IntOf(c[key]) : 0;
    public int Attachments => TeamProjectAdoptionValue.IntOf(Contents["attachments"]);

    /// <summary>Accepted collaborators, one decision each (a person on several projects gets one row per project).</summary>
    public IReadOnlyList<Collaborator> People
    {
        get
        {
            var seen = new HashSet<string>();
            return Collaborators.Where(c => c.DecisionId is { } id && seen.Add(id)).ToList();
        }
    }

    public TeamProjectConnectionEffects ExpectedConnectionEffects()
    {
        if (!SupportsConnectionPause) throw TeamProjectAdoptionValue.Invalid;
        var c = Contents;
        return new TeamProjectConnectionEffects(new JsonObject
        {
            ["email_routes_paused"] = TeamProjectAdoptionValue.IntOf(c["email_routes"]),
            ["project_webhooks_paused"] = TeamProjectAdoptionValue.IntOf(c["project_webhooks"]) - TeamProjectAdoptionValue.IntOf(c["pending_project_webhooks"]),
            ["pending_webhooks_cancelled"] = TeamProjectAdoptionValue.IntOf(c["pending_project_webhooks"]),
            ["global_webhooks_excluded"] = TeamProjectAdoptionValue.IntOf(c["global_webhooks"]),
            ["queued_updates_discarded"] = TeamProjectAdoptionValue.IntOf(c["queued_webhook_events"]),
        });
    }

    /// <summary>Whether a project ends up archived because it, a parent or the destination is archived.</summary>
    public bool InheritsArchiveAfter(Project project)
    {
        if (DestinationArchived) return true;
        var map = Projects.ToDictionary(p => p.Id);
        var parent = project.Parent;
        while (parent is not null && map.TryGetValue(parent, out var ancestor))
        {
            if (ancestor.Archived) return true;
            parent = ancestor.Parent;
        }
        return false;
    }

    public TeamProjectAdoptionInspection(JsonObject raw, TeamProjectAdoptionScope scope)
    {
        var invalid = TeamProjectAdoptionValue.Invalid;
        if (!TeamProjectAdoptionValue.IsNumber(raw["project_adoption_protocol"], 1) || raw.Str("account") != scope.Account || !Echoes(raw, scope.Body)
            || raw.Str("inspection_token") is not { } token || !TeamTaskMoveReview.ValidToken(token)
            || !TeamProjectAdoptionValue.Is(raw, "creates_memberships", false) || !TeamProjectAdoptionValue.Is(raw, "sends_invitations", false) || !TeamProjectAdoptionValue.Is(raw, "automatic_undo", false)
            || !TeamProjectAdoptionValue.Flag(raw, "commit_supported", out var enabled) || !TeamProjectAdoptionValue.Flag(raw, "destination_archived", out var archived)
            || raw.Obj("contents") is not { } contents || contents.Obj("counts") is not { } counts
            || Encoding.UTF8.GetByteCount(raw.ToJsonString(Rec.Compact)) > 3_000_000) throw invalid;
        Scope = scope; Token = token; TeamName = TeamOrganizationValue.Name(raw["team_name"]); CommitSupported = enabled; DestinationArchived = archived;
        TeamMembers = TeamProjectAdoptionValue.Count(raw["team_member_count"], 2000);

        var projects = TeamOrganizationValue.Rows(raw["projects"], 1000).Select(row =>
        {
            if (!TeamProjectAdoptionValue.Flag(row, "is_archived", out var own) || !TeamProjectAdoptionValue.Flag(row, "source_ancestor_archived", out var inherited)) throw invalid;
            var name = row.ContainsKey("name") && row["name"] is null ? null : TeamOrganizationValue.Name(row["name"]);
            return new Project(TeamOrganizationValue.Id(row["id"]), TeamOrganizationValue.Id(row["root_id"]), TeamValue.OptionalId(row, "parent_id"),
                TeamProjectAdoptionValue.Count(row["depth"], 20), name, own, inherited);
        }).ToList();
        if (projects.Count == 0 || projects.Select(p => p.Id).Distinct().Count() != projects.Count
            || !projects.Where(p => p.Depth == 1).Select(p => p.Id).ToHashSet().SetEquals(scope.Roots)) throw invalid;
        var map = projects.ToDictionary(p => p.Id);
        foreach (var p in projects)
        {
            if (p.Depth <= 0 || !scope.Roots.Contains(p.Root)) throw invalid;
            if (p.Depth == 1) { if (p.Id != p.Root || p.Parent != scope.Parent) throw invalid; }
            else if (p.Parent is not { } pid || !map.TryGetValue(pid, out var parent) || parent.Root != p.Root || parent.Depth + 1 != p.Depth) throw invalid;
        }
        Projects = projects;

        var collaborators = TeamOrganizationValue.Rows(raw["collaborators"], 1000).Select(row =>
        {
            if (row.Str("status") is not ("accepted" or "pending" or "declined") || !TeamProjectAdoptionValue.Flag(row, "eligible", out var eligible)) throw invalid;
            var user = TeamValue.OptionalId(row, "user_id"); var project = TeamOrganizationValue.Id(row["project_id"]);
            if (!map.ContainsKey(project) || (user is null && eligible)) throw invalid;
            string? email;
            if (row.ContainsKey("email") && row["email"] is null) email = null;
            else
            {
                if (row["email"] is not JsonValue ev || !ev.TryGetValue<string>(out var s) || Encoding.UTF8.GetByteCount(s) > 320 || CloudText.HasControl(s)) throw invalid;
                email = s;
            }
            return new Collaborator(TeamOrganizationValue.Id(row["id"]), project, user, email, row.Str("status")!, eligible);
        }).ToList();
        if (collaborators.Select(c => c.Id).Distinct().Count() != collaborators.Count) throw invalid;
        Collaborators = collaborators;

        if (raw.ContainsKey("child_history_protocol") && !TeamProjectAdoptionValue.IsNumber(raw["child_history_protocol"], 1)) throw invalid;
        SupportsChildHistory = raw.ContainsKey("child_history_protocol");

        var custodyKeys = new[] { "child_record_custody_protocol", "subtask_undo_policy", "private_subtask_undo_count" };
        if (!raw.ContainsKey("child_record_custody_protocol") && custodyKeys.All(k => !contents.ContainsKey(k))) { SupportsChildRecordCustody = false; PrivateSubtaskUndoCount = 0; }
        else
        {
            if (!TeamProjectAdoptionValue.IsNumber(raw["child_record_custody_protocol"], 1) || !TeamProjectAdoptionValue.IsNumber(contents["child_record_custody_protocol"], 1)
                || contents.Str("subtask_undo_policy") != "kept_private_no_restore") throw invalid;
            SupportsChildRecordCustody = true;
            PrivateSubtaskUndoCount = TeamProjectAdoptionValue.Count(contents["private_subtask_undo_count"], 64);
        }

        var kinds = new HashSet<string>(["projects", "tasks", "sections", "project_collaborators", "task_comments", "task_mentions", "task_assignment_provenance", "task_activity"]);
        if (SupportsChildHistory) kinds.Add("task_node_activity");
        if (!kinds.SetEquals(counts.Select(p => p.Key)) || kinds.Sum(k => (long)TeamProjectAdoptionValue.Count(counts[k], 100_000)) > 100_000
            || TeamProjectAdoptionValue.Count(counts["projects"], 1000) != projects.Count || TeamProjectAdoptionValue.Count(counts["tasks"], 10_000) < 0
            || TeamProjectAdoptionValue.Count(counts["project_collaborators"], 1000) != collaborators.Count) throw invalid;
        TeamProjectAdoptionValue.Count(contents["content_bytes"], 33_554_432);
        foreach (var key in new[] { "attachments", "inline_files", "external_files", "provider_files", "email_routes", "webhooks" }) TeamProjectAdoptionValue.Count(contents[key]);
        foreach (var key in new[] { "queued_webhook_events", "inflight_webhook_events" }) if (contents[key] is { } v) TeamProjectAdoptionValue.Count(v, 100_000);

        SupportsConnectionPause = TeamProjectAdoptionValue.IsNumber(raw["connection_pause_protocol"], 1);
        if (SupportsConnectionPause)
        {
            if (!TeamProjectAdoptionValue.Flag(raw, "connection_pause_supported", out var supported)) throw invalid;
            ConnectionPauseSupported = supported;
            foreach (var key in new[] { "project_webhooks", "pending_project_webhooks", "global_webhooks", "queued_webhook_events", "inflight_webhook_events" }) TeamProjectAdoptionValue.Count(contents[key], 100_000);
            if (TeamProjectAdoptionValue.IntOf(contents["pending_project_webhooks"]) > TeamProjectAdoptionValue.IntOf(contents["project_webhooks"])
                || TeamProjectAdoptionValue.IntOf(contents["project_webhooks"]) + TeamProjectAdoptionValue.IntOf(contents["global_webhooks"]) != TeamProjectAdoptionValue.IntOf(contents["webhooks"])) throw invalid;
        }
        else
        {
            if (raw.ContainsKey("connection_pause_protocol") || raw.ContainsKey("connection_pause_supported")) throw invalid;
            ConnectionPauseSupported = false;
        }

        var eligibility = new Dictionary<string, bool>();
        foreach (var person in collaborators)
            if (person.DecisionId is { } id)
            {
                if (eligibility.TryGetValue(id, out var known) && known != person.Eligible) throw invalid;
                eligibility[id] = person.Eligible;
            }

        FileInventory = contents.ContainsKey("file_custody") ? new TeamProjectFileInventory(contents["file_custody"]) : null;
        if (FileInventory is { } files && (files.Count > (contents.ContainsKey("provider_files") ? TeamProjectAdoptionValue.IntOf(contents["provider_files"]) : -1) || (files.Count != 0 && enabled))) throw invalid;
        if (raw.ContainsKey("file_preparation"))
        {
            if (raw["file_preparation"] is not JsonObject fields || !new HashSet<string> { "protocol", "enabled" }.SetEquals(fields.Select(p => p.Key)) || !TeamProjectAdoptionValue.IsNumber(fields["protocol"], 1)
                || !TeamProjectAdoptionValue.Flag(fields, "enabled", out var preparation)) throw invalid;
            if (preparation && !((FileInventory?.Stored ?? 0) > 0 && FileInventory?.Legacy == 0 && FileInventory?.Unavailable == 0)) throw invalid;
            FilePreparationSupported = preparation;
        }
        else FilePreparationSupported = false;

        RecordingInventory = contents.ContainsKey("recording_custody") ? new TeamProjectRecordingInventory(contents["recording_custody"]) : null;
        RecordingTransferSupported = Capability(contents, "recording_transfer", recordings => recordings.Published > 0 && recordings.Pending == 0 && recordings.Retained == 0 && recordings.Unavailable == 0);
        RecordingUnfinishedTransferSupported = Capability(contents, "recording_unfinished_transfer", recordings => recordings.Pending > 0 && recordings.Retained == 0 && recordings.Unavailable == 0);
        RecordingPrivateHistoryTransferSupported = Capability(contents, "recording_private_history_transfer", recordings => recordings.Retained > 0 && recordings.Unavailable == 0);
        Contents = contents.Clone();
        Raw = raw.Clone();
    }

    bool Capability(JsonObject contents, string key, Func<TeamProjectRecordingInventory, bool> supportedWhen)
    {
        if (!contents.ContainsKey(key)) return false;
        if (contents[key] is not JsonObject values || !new HashSet<string> { "protocol", "supported" }.SetEquals(values.Select(p => p.Key)) || !TeamProjectAdoptionValue.IsNumber(values["protocol"], 1)
            || !TeamProjectAdoptionValue.Flag(values, "supported", out var supported) || RecordingInventory is not { } recordings) throw TeamProjectAdoptionValue.Invalid;
        if (supported && !supportedWhen(recordings)) throw TeamProjectAdoptionValue.Invalid;
        return supported;
    }

    /// <summary>True when every identity field of the scope is echoed back unchanged.</summary>
    internal static bool Echoes(JsonObject raw, JsonObject body) => body.All(p => raw.ContainsKey(p.Key) && Rec.Same(raw[p.Key], p.Value));

    /// <summary>The body of a review request: the scope, the inspection proof, one decision per accepted collaborator, and each consent given.</summary>
    public JsonObject ReviewBody(IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? files = null)
    {
        var people = People;
        if (decisions.Count != people.Count || !decisions.Select(d => d.Id).ToHashSet().SetEquals(people.Select(p => p.DecisionId!))
            || !decisions.All(d => d.Choice == TeamProjectAdoptionChoice.Retire || people.First(p => p.DecisionId == d.Id).Eligible)) throw TeamProjectAdoptionValue.Invalid;
        var body = Scope.Body;
        body["inspection_token"] = Token;
        body["decisions"] = new JsonArray(decisions.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => (JsonNode?)d.Body).ToArray());
        if (connection is { } c)
        {
            if (!SupportsConnectionPause || !HasConnections) throw TeamProjectAdoptionValue.Invalid;
            body["connection_policy"] = c.Wire();
        }
        if (recording is { } policy)
        {
            if (policy != SupportedRecordingPolicy || RecordingInventory is not { } inventory) throw TeamProjectAdoptionValue.Invalid;
            body["recording_policy"] = policy.Wire();
            if (policy.ReviewsUnfinishedCount())
            {
                body["recording_count"] = inventory.Published;
                body["unfinished_recording_count"] = inventory.Pending;
            }
            if (policy == TeamProjectRecordingPolicy.PrivateHistory) body["retained_recording_count"] = inventory.Retained;
        }
        if (files is { } consent)
        {
            if (!FilePreparationSupported || !consent.Request.Matches(this)) throw TeamProjectAdoptionValue.Invalid;
            body["file_policy"] = consent.Policy;
        }
        return body;
    }

    public bool Equals(TeamProjectAdoptionInspection? other)
        => other is not null && Scope.Equals(other.Scope) && Token == other.Token && TeamName == other.TeamName && Projects.SequenceEqual(other.Projects) && Collaborators.SequenceEqual(other.Collaborators)
            && Rec.Same(Contents, other.Contents) && CommitSupported == other.CommitSupported && DestinationArchived == other.DestinationArchived && TeamMembers == other.TeamMembers
            && SupportsConnectionPause == other.SupportsConnectionPause && ConnectionPauseSupported == other.ConnectionPauseSupported && SupportsChildHistory == other.SupportsChildHistory
            && SupportsChildRecordCustody == other.SupportsChildRecordCustody && PrivateSubtaskUndoCount == other.PrivateSubtaskUndoCount
            && Equals(FileInventory, other.FileInventory) && FilePreparationSupported == other.FilePreparationSupported && Equals(RecordingInventory, other.RecordingInventory)
            && RecordingTransferSupported == other.RecordingTransferSupported && RecordingUnfinishedTransferSupported == other.RecordingUnfinishedTransferSupported
            && RecordingPrivateHistoryTransferSupported == other.RecordingPrivateHistoryTransferSupported;
    public override bool Equals(object? obj) => Equals(obj as TeamProjectAdoptionInspection);
    public override int GetHashCode() => HashCode.Combine(Token, Projects.Count);
}

/// <summary>
/// The service's review of a transfer: the effective access each person ends up with, what is cleared or closed, the proof a command must carry,
/// and whether it may be committed (the Mac's <c>TeamProjectAdoptionReview</c>).
/// </summary>
public sealed class TeamProjectAdoptionReview : IEquatable<TeamProjectAdoptionReview>
{
    public TeamProjectAdoptionInspection Inspection { get; }
    public IReadOnlyList<TeamProjectAdoptionDecision> Decisions { get; }
    public IReadOnlyDictionary<string, TeamProjectRole> EffectiveRoles { get; }
    public string Token { get; }
    public string ExpiresText { get; }
    public DateTimeOffset Expires { get; }
    public int AssignmentsCleared { get; }
    public int InvitationsClosed { get; }
    public bool NeedsFileCustody { get; }
    public bool NeedsIntegrationPause { get; }
    public TeamProjectConnectionPolicy? ConnectionPolicy { get; }
    public TeamProjectConnectionEffects? ConnectionEffects { get; }
    public TeamProjectRecordingPolicy? RecordingPolicy { get; }
    /// <summary>The person's reviewed choice to share prepared private file copies, when the transfer has stored files.</summary>
    public ProjectFileConsent? FileConsent { get; }

    public int? RecordingCount => RecordingPolicy is null ? null : Inspection.RecordingInventory?.Published;
    public int? UnfinishedRecordingCount => RecordingPolicy?.ReviewsUnfinishedCount() == true ? Inspection.RecordingInventory?.Pending : null;
    public int? RetainedRecordingCount => RecordingPolicy == TeamProjectRecordingPolicy.PrivateHistory ? Inspection.RecordingInventory?.Retained : null;

    public override string ToString() => "Private project transfer review";

    /// <summary>
    /// True when this transfer can be sent: the service allows it (or a pause covers the connections, or the person consented to share prepared file copies), no
    /// provider files remain without that consent, recordings are consented to, connections are paused, and no outgoing update is still finishing.
    /// </summary>
    public bool CanCommit
        => (Inspection.CommitSupported || (ConnectionPolicy == TeamProjectConnectionPolicy.Pause && Inspection.ConnectionPauseSupported) || FileConsent is not null) && !NeedsFileCustody && !NeedsIntegrationPause
            && (!Inspection.NeedsRecordingCustody || (RecordingPolicy is not null && RecordingPolicy == Inspection.SupportedRecordingPolicy))
            && (!Inspection.HasConnections || ConnectionPolicy == TeamProjectConnectionPolicy.Pause) && Inspection.InflightUpdates == 0;

    public TeamProjectAdoptionReview(JsonObject raw, TeamProjectAdoptionInspection inspection, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? fileConsent = null)
    {
        var invalid = TeamProjectAdoptionValue.Invalid;
        inspection.ReviewBody(decisions, connection, recording, fileConsent);
        if (!new TeamProjectAdoptionInspection(raw, inspection.Scope).Equals(inspection)
            || raw.Str("review_token") is not { } token || !TeamTaskMoveReview.ValidToken(token) || raw.Str("expires_at") is not { } expiresText
            || !TeamProjectAdoptionValue.Flag(raw, "requires_provider_custody", out var files) || !TeamProjectAdoptionValue.Flag(raw, "requires_integration_pause", out var integrations)) throw invalid;
        var roles = new Dictionary<string, TeamProjectRole>(); var parsed = new List<TeamProjectAdoptionDecision>();
        foreach (var row in TeamOrganizationValue.Rows(raw["decisions"], 1000))
        {
            if (!new HashSet<string> { "project_id", "user_id", "role", "effective_role" }.SetEquals(row.Select(p => p.Key))) throw invalid;
            var plain = row.Clone(); plain.Remove("effective_role");
            var d = new TeamProjectAdoptionDecision(plain); parsed.Add(d);
            if (row["effective_role"] is not null)
            {
                if (TeamCompletionRoles.Parse(row.Str("effective_role")) is not { } role) throw invalid;
                roles[d.Id] = role;
            }
        }
        if (parsed.Count != decisions.Count || parsed.Select(d => d.Id).Distinct().Count() != parsed.Count
            || !parsed.OrderBy(d => d.Id, StringComparer.Ordinal).SequenceEqual(decisions.OrderBy(d => d.Id, StringComparer.Ordinal))
            || files != ((inspection.Contents.ContainsKey("provider_files") ? TeamProjectAdoptionValue.IntOf(inspection.Contents["provider_files"]) > 0 : false) && fileConsent is null)
            || integrations != (connection is null && inspection.HasConnections)) throw invalid;
        Inspection = inspection; Decisions = parsed; EffectiveRoles = roles; Token = token; ExpiresText = expiresText; Expires = TeamProjectAdoptionValue.Date(raw["expires_at"]);
        AssignmentsCleared = TeamProjectAdoptionValue.Count(raw["assignments_cleared"], 1_000_010_000);
        InvitationsClosed = TeamProjectAdoptionValue.Count(raw["invitations_closed"], 1000);
        if (InvitationsClosed != inspection.Collaborators.Count) throw invalid;
        if (!Rec.Same(raw["connection_policy"], connection is { } cp ? JsonValue.Create(cp.Wire()) : null)) throw invalid;
        ConnectionPolicy = connection;
        if (connection == TeamProjectConnectionPolicy.Pause)
        {
            if (integrations || raw.Obj("connection_effects") is not { } effects) throw invalid;
            var value = new TeamProjectConnectionEffects(effects);
            if (!value.Equals(inspection.ExpectedConnectionEffects())) throw invalid;
            ConnectionEffects = value;
        }
        else
        {
            if (raw["connection_effects"] is not null) throw invalid;
            ConnectionEffects = null;
        }
        if (!Rec.Same(raw["recording_policy"], recording is { } rp ? JsonValue.Create(rp.Wire()) : null)) throw invalid;
        if (recording is not null)
        {
            if (TeamProjectAdoptionValue.Count(raw["recording_count"], 10_000) != inspection.RecordingInventory?.Published) throw invalid;
        }
        else if (raw["recording_count"] is not null) throw invalid;
        if (recording?.ReviewsUnfinishedCount() == true)
        {
            if (TeamProjectAdoptionValue.Count(raw["unfinished_recording_count"], 10_000) != inspection.RecordingInventory?.Pending) throw invalid;
        }
        else if (raw["unfinished_recording_count"] is not null) throw invalid;
        if (recording == TeamProjectRecordingPolicy.PrivateHistory)
        {
            if (TeamProjectAdoptionValue.Count(raw["retained_recording_count"], 10_000) != inspection.RecordingInventory?.Retained) throw invalid;
        }
        else if (raw["retained_recording_count"] is not null) throw invalid;
        if (fileConsent is not null)
        {
            if (!Rec.Same(raw["file_policy"], fileConsent.Policy)) throw invalid;
            fileConsent.ValidateReview(raw["file_transfer"]);
        }
        else if (raw["file_policy"] is not null || raw["file_transfer"] is not null) throw invalid;
        FileConsent = fileConsent;
        RecordingPolicy = recording;
        NeedsFileCustody = files; NeedsIntegrationPause = integrations;
    }

    public bool Equals(TeamProjectAdoptionReview? other)
        => other is not null && Inspection.Equals(other.Inspection) && Decisions.SequenceEqual(other.Decisions) && Token == other.Token && ExpiresText == other.ExpiresText
            && AssignmentsCleared == other.AssignmentsCleared && InvitationsClosed == other.InvitationsClosed && ConnectionPolicy == other.ConnectionPolicy
            && Equals(ConnectionEffects, other.ConnectionEffects) && RecordingPolicy == other.RecordingPolicy && Equals(FileConsent, other.FileConsent)
            && EffectiveRoles.Count == other.EffectiveRoles.Count && EffectiveRoles.All(p => other.EffectiveRoles.TryGetValue(p.Key, out var r) && r == p.Value);
    public override bool Equals(object? obj) => Equals(obj as TeamProjectAdoptionReview);
    public override int GetHashCode() => HashCode.Combine(Token, Expires);
}

/// <summary>
/// A reviewed transfer request (the Mac's <c>TeamProjectAdoptionCommand</c>). Only identities, counts, the review proof and a unique request id: no
/// project names or task text. A lost reply is retried as exactly the same body, even after the review expired.
/// </summary>
public sealed class TeamProjectAdoptionCommand : IEquatable<TeamProjectAdoptionCommand>
{
    public const string StoragePrefix = "team-project-adoption-v1.";
    public const int MaximumStoredBytes = 300_000;
    public static BackendException Invalid => TeamProjectAdoptionValue.Invalid;

    public string Account { get; }
    public string Origin { get; }
    public JsonObject Body { get; }
    public IReadOnlyList<string> Projects { get; }
    public int AssignmentsCleared { get; }
    public int InvitationsClosed { get; }
    public TeamProjectAdoptionScope Scope { get; }
    public TeamProjectConnectionEffects? ConnectionEffects { get; }
    public int? RecordingCount { get; }
    public int? UnfinishedRecordingCount { get; }
    public int? RetainedRecordingCount { get; }
    /// <summary>The reviewed file consent this request carries; kept so a cold start can show it and retry the exact same request.</summary>
    public ProjectFileConsent? FileConsent { get; }

    public TeamProjectRecordingPolicy? RecordingPolicy => TeamProjectRecordingPolicies.Parse(Body.Str("recording_policy"));
    public TeamProjectConnectionPolicy? ConnectionPolicy => TeamProjectConnectionPolicies.Parse(Body.Str("connection_policy"));
    public string Id => Body.StrOr("request_id");
    public DateTimeOffset Expires => TeamProjectAdoptionValue.Date(Body["expires_at"]);

    public override string ToString() => "Private project transfer request";

    /// <summary>Builds the request for a review that can be committed and is still valid (not expired, and no more than 16 minutes away).</summary>
    public static TeamProjectAdoptionCommand FromReview(TeamProjectAdoptionReview review, string? requestId = null, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        if (!review.CanCommit || review.Expires <= at || review.Expires > at.AddMinutes(16)) throw Invalid;
        var i = review.Inspection;
        var body = i.ReviewBody(review.Decisions, review.ConnectionPolicy, review.RecordingPolicy, review.FileConsent);
        body["review_token"] = review.Token; body["expires_at"] = review.ExpiresText; body["request_id"] = (requestId ?? Rec.NewId()).ToLowerInvariant();
        return new TeamProjectAdoptionCommand(i.Scope.Account, i.Scope.Origin, body, i.Projects.Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal).ToList(), review.AssignmentsCleared, review.InvitationsClosed,
            review.ConnectionEffects, review.RecordingCount, review.UnfinishedRecordingCount, review.RetainedRecordingCount, review.FileConsent);
    }

    public TeamProjectAdoptionCommand(string account, string origin, JsonObject body, IReadOnlyList<string> projects, int assignmentsCleared, int invitationsClosed,
        TeamProjectConnectionEffects? connectionEffects = null, int? recordingCount = null, int? unfinishedRecordingCount = null, int? retainedRecordingCount = null, ProjectFileConsent? fileConsent = null)
    {
        var incoming = TeamProjectRecordingPolicies.Parse(body.Str("recording_policy"));
        var expected = new HashSet<string> { "team_id", "roots", "visibility", "folder_id", "parent_id", "inspection_token", "decisions", "review_token", "expires_at", "request_id" };
        if (body.ContainsKey("connection_policy")) expected.Add("connection_policy");
        if (body.ContainsKey("recording_policy")) expected.Add("recording_policy");
        if (body.ContainsKey("file_policy")) expected.Add("file_policy");
        if (incoming?.ReviewsUnfinishedCount() == true) { expected.Add("recording_count"); expected.Add("unfinished_recording_count"); }
        if (incoming == TeamProjectRecordingPolicy.PrivateHistory) expected.Add("retained_recording_count");
        if (!expected.SetEquals(body.Select(p => p.Key)) || TeamProjectAdoptionVisibilities.Parse(body.Str("visibility")) is not { } visibility
            || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > 262_144) throw Invalid;
        var roots = TeamProjectAdoptionValue.Ids(body["roots"], 100);
        Scope = new TeamProjectAdoptionScope(account, origin, TeamOrganizationValue.Id(body["team_id"]), roots, visibility, TeamValue.OptionalId(body, "folder_id"), TeamValue.OptionalId(body, "parent_id"));
        var list = projects.ToList();
        if (!TeamProjectAdoptionValue.Ids(Rec.ArrayOf(list), 1000).SequenceEqual(list) || !roots.ToHashSet().IsSubsetOf(list) || (Scope.Parent is not null && list.Contains(Scope.Parent))
            || assignmentsCleared < 0 || assignmentsCleared > 1_000_010_000 || invitationsClosed is < 0 or > 1000) throw Invalid;
        TeamOrganizationValue.Id(body["request_id"]); TeamProjectAdoptionValue.Date(body["expires_at"]);
        foreach (var k in new[] { "inspection_token", "review_token" }) if (body.Str(k) is not { } t || !TeamTaskMoveReview.ValidToken(t)) throw Invalid;
        var choices = TeamOrganizationValue.Rows(body["decisions"], 1000).Select(r => new TeamProjectAdoptionDecision(r)).ToList();
        var ids = choices.Select(c => c.Id).ToList();
        if (choices.Count > invitationsClosed || ids.Distinct().Count() != ids.Count || !choices.All(c => list.Contains(c.Project)) || !ids.SequenceEqual(ids.OrderBy(i => i, StringComparer.Ordinal))) throw Invalid;

        if (body.ContainsKey("connection_policy"))
        {
            if (body.Str("connection_policy") != "pause" || connectionEffects is null) throw Invalid;
            _ = new TeamProjectConnectionEffects(connectionEffects.Body);
        }
        else if (connectionEffects is not null) throw Invalid;
        ConnectionEffects = connectionEffects;

        if (body.ContainsKey("recording_policy"))
        {
            if (incoming is not { } policy || recordingCount is not { } count) throw Invalid;
            if (policy == TeamProjectRecordingPolicy.Published)
            {
                if (count is < 1 or > 10_000 || unfinishedRecordingCount is not null || retainedRecordingCount is not null) throw Invalid;
            }
            else
            {
                var minimumUnfinished = policy == TeamProjectRecordingPolicy.PrivateHistory ? 0 : 1;
                if (count is < 0 or > 10_000 || unfinishedRecordingCount is not { } unfinished || unfinished < minimumUnfinished || unfinished > 10_000 || count + unfinished > 10_000
                    || TeamProjectAdoptionValue.Count(body["recording_count"], 10_000) != count || TeamProjectAdoptionValue.Count(body["unfinished_recording_count"], 10_000) != unfinished) throw Invalid;
                if (policy == TeamProjectRecordingPolicy.PrivateHistory)
                {
                    if (retainedRecordingCount is not { } retained || retained is < 1 or > 10_000 || count + unfinished + retained > 10_000
                        || TeamProjectAdoptionValue.Count(body["retained_recording_count"], 10_000) != retained) throw Invalid;
                }
                else if (retainedRecordingCount is not null) throw Invalid;
            }
        }
        else if (recordingCount is not null || unfinishedRecordingCount is not null || retainedRecordingCount is not null) throw Invalid;

        if (fileConsent is not null)
        {
            if (!Rec.Same(body["file_policy"], fileConsent.Policy) || !fileConsent.Request.Scope.Equals(Scope) || body.Str("inspection_token") != fileConsent.Request.InspectionToken) throw Invalid;
        }
        else if (body.ContainsKey("file_policy")) throw Invalid;
        FileConsent = fileConsent;
        RecordingCount = recordingCount; UnfinishedRecordingCount = unfinishedRecordingCount; RetainedRecordingCount = retainedRecordingCount;
        Account = account; Origin = origin; Body = body.Clone(); Projects = list; AssignmentsCleared = assignmentsCleared; InvitationsClosed = invitationsClosed;
    }

    /// <summary>The stored form, kept in the secret vault.</summary>
    public string ToJson()
    {
        var o = new JsonObject
        {
            ["account"] = Account, ["origin"] = Origin, ["body"] = Body.Clone(), ["projects"] = Rec.ArrayOf(Projects), ["assignmentsCleared"] = AssignmentsCleared, ["invitationsClosed"] = InvitationsClosed,
        };
        if (ConnectionEffects is not null) o["connectionEffects"] = ConnectionEffects.Body;
        if (RecordingCount is { } r) o["recordingCount"] = r;
        if (UnfinishedRecordingCount is { } u) o["unfinishedRecordingCount"] = u;
        if (RetainedRecordingCount is { } t) o["retainedRecordingCount"] = t;
        if (FileConsent is not null) o["fileConsent"] = FileConsent.ToJson();
        return o.ToJsonString(Rec.Compact);
    }

    public static TeamProjectAdoptionCommand FromJson(string json)
    {
        try
        {
            var o = Rec.ParseObject(json);
            return new TeamProjectAdoptionCommand(o.StrOr("account"), o.StrOr("origin"), o.Obj("body") ?? throw Invalid, o.Strings("projects"), Number(o["assignmentsCleared"]) ?? throw Invalid, Number(o["invitationsClosed"]) ?? throw Invalid,
                o.ContainsKey("connectionEffects") ? new TeamProjectConnectionEffects(o.Obj("connectionEffects") ?? throw Invalid) : null,
                Optional(o, "recordingCount"), Optional(o, "unfinishedRecordingCount"), Optional(o, "retainedRecordingCount"),
                o.ContainsKey("fileConsent") ? ProjectFileConsent.FromJson(o["fileConsent"]) : null);
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) { throw Invalid; }
    }

    static int? Number(JsonNode? node) => SharedWire.Integer(node) is { } n && n <= int.MaxValue ? (int)n : null;
    static int? Optional(JsonObject o, string key) => !o.ContainsKey(key) ? null : Number(o[key]) ?? throw Invalid;

    /// <summary>Checks the service's answer against what was asked (same account, request, identities, counts, policies) and returns the receipt.</summary>
    public TeamProjectAdoptionReceipt Confirmed(JsonObject raw)
    {
        if (!TeamProjectAdoptionValue.IsNumber(raw["project_adoption_protocol"], 1) || raw.Str("account") != Account || raw.Str("request_id") != Id || !TeamProjectAdoptionValue.Is(raw, "applied", true)
            || !TeamProjectAdoptionValue.Is(raw, "automatic_undo", false) || !TeamProjectAdoptionValue.Flag(raw, "replayed", out var replayed) || !TeamProjectAdoptionInspection.Echoes(raw, Scope.Body)
            || !TeamProjectAdoptionValue.Ids(raw["project_ids"], 1000).SequenceEqual(Projects) || TeamProjectAdoptionValue.Count(raw["assignments_cleared"]) != AssignmentsCleared
            || TeamProjectAdoptionValue.Count(raw["invitations_closed"]) != InvitationsClosed) throw Invalid;
        if (!Rec.Same(raw["connection_policy"], Body["connection_policy"]) || !Rec.Same(raw["connection_effects"], ConnectionEffects?.Body)) throw Invalid;
        if (!Rec.Same(raw["recording_policy"], Body["recording_policy"])) throw Invalid;
        CheckCount(raw, "recording_count", RecordingCount);
        CheckCount(raw, "unfinished_recording_count", UnfinishedRecordingCount);
        CheckCount(raw, "retained_recording_count", RetainedRecordingCount);
        if (!Rec.Same(raw["file_transfer"], FileConsent?.Receipt)) throw Invalid;
        return new TeamProjectAdoptionReceipt(this, replayed);
    }

    static void CheckCount(JsonObject raw, string key, int? expected)
    {
        if (expected is { } n) { if (TeamProjectAdoptionValue.Count(raw[key], 10_000) != n) throw Invalid; }
        else if (raw[key] is not null) throw Invalid;
    }

    public bool Equals(TeamProjectAdoptionCommand? other)
        => other is not null && Account == other.Account && Origin == other.Origin && Rec.Same(Body, other.Body) && Projects.SequenceEqual(other.Projects) && AssignmentsCleared == other.AssignmentsCleared
            && InvitationsClosed == other.InvitationsClosed && Equals(ConnectionEffects, other.ConnectionEffects) && RecordingCount == other.RecordingCount
            && UnfinishedRecordingCount == other.UnfinishedRecordingCount && RetainedRecordingCount == other.RetainedRecordingCount && Equals(FileConsent, other.FileConsent);
    public override bool Equals(object? obj) => Equals(obj as TeamProjectAdoptionCommand);
    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>What the service confirmed: the whole reviewed forest transferred. <see cref="Replayed"/> is true when the service had already applied the request.</summary>
public sealed record TeamProjectAdoptionReceipt(TeamProjectAdoptionCommand Command, bool Replayed);

/// <summary>The network side of a transfer, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamProjectAdoptionService
{
    string Account { get; }
    string Origin { get; }
    /// <summary>The person's teams (to choose the destination).</summary>
    Task<TeamOrganizationOverview> TeamsAsync(CancellationToken ct = default);
    /// <summary>One team with its folders and members.</summary>
    Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default);
    Task<TeamProjectAdoptionInspection> InspectAsync(TeamProjectAdoptionScope scope, CancellationToken ct = default);
    Task<TeamProjectAdoptionReview> ReviewAsync(TeamProjectAdoptionInspection inspection, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? files = null, CancellationToken ct = default);
    Task<TeamProjectAdoptionReceipt> AdoptAsync(TeamProjectAdoptionCommand command, CancellationToken ct = default);
}

/// <summary>
/// The hosted implementation, as the Mac's <c>Backend.inspectProjectAdoption</c>, <c>reviewProjectAdoption</c> and <c>adoptProjects</c>: one
/// <c>POST /rest/v1/rpc/taskfold_team_project_adoption</c> with <c>{"operation": inspect|review|adopt, "body": {...}}</c>, an answer of at most 3 MB, no caching.
/// A refusal other than sign-in is reported as <see cref="TeamProjectAdoptionValue.Invalid"/>, never with server text.
/// </summary>
public sealed class TeamProjectAdoptionClient : ITeamProjectAdoptionService
{
    public const string Function = "taskfold_team_project_adoption";
    public const int MaximumBytes = 3_000_000;
    readonly Backend _backend;

    public string Account { get; }
    public string Origin { get; }

    public TeamProjectAdoptionClient(Backend backend)
    {
        _backend = backend;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    /// <summary>The request envelope: <c>{"operation": operation, "body": body}</c>.</summary>
    public static JsonObject Envelope(string operation, JsonObject body) => new() { ["operation"] = operation, ["body"] = body };

    async Task<JsonObject> SendAsync(string operation, JsonObject body, string account, string origin, CancellationToken ct)
    {
        if (account != Account || origin != Origin || _backend.Session?.User.Id != account) throw new OperationCanceledException("The account or server changed.");
        try { return await TeamRpc.CallAsync(_backend, Function, Envelope(operation, body), account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") { throw; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.Offline or BackendErrorKind.Transient) { throw; }
        catch (BackendException e) when (e.Kind == BackendErrorKind.Rejected && e.Code is null && e.Message.Contains("too large", StringComparison.Ordinal)) { throw new BackendException(BackendErrorKind.Rejected, TeamProjectAdoptionValue.TooLargeMessage); }
        catch (BackendException) { throw TeamProjectAdoptionValue.Invalid; }
    }

    public Task<TeamOrganizationOverview> TeamsAsync(CancellationToken ct = default) => new TeamOrganizationClient(_backend).OverviewAsync(ct);
    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => new TeamOrganizationClient(_backend).DetailAsync(team, ct);

    public async Task<TeamProjectAdoptionInspection> InspectAsync(TeamProjectAdoptionScope scope, CancellationToken ct = default)
        => new(await SendAsync("inspect", scope.Body, scope.Account, scope.Origin, ct).ConfigureAwait(false), scope);

    public async Task<TeamProjectAdoptionReview> ReviewAsync(TeamProjectAdoptionInspection inspection, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? files = null, CancellationToken ct = default)
    {
        var body = inspection.ReviewBody(decisions, connection, recording, files);
        return new(await SendAsync("review", body, inspection.Scope.Account, inspection.Scope.Origin, ct).ConfigureAwait(false), inspection, decisions, connection, recording, files);
    }

    public async Task<TeamProjectAdoptionReceipt> AdoptAsync(TeamProjectAdoptionCommand command, CancellationToken ct = default)
        => command.Confirmed(await SendAsync("adopt", command.Body, command.Account, command.Origin, ct).ConfigureAwait(false));
}

/// <summary>
/// Sends a reviewed transfer with the Mac's recovery rules (<c>TeamProjectAdoptionModel</c>): the request is saved before it is sent, a lost reply is retried
/// as exactly the same body (even after the review expired), another window cannot replace a saved request, and clearing a saved request is local only:
/// it does not undo a transfer the service may already have made.
/// </summary>
public sealed class TeamProjectAdoptionModel(string account, string origin, TeamCommandVault vault, ITeamProjectAdoptionService service, Func<bool>? isCurrent = null)
{
    readonly Func<bool> _isCurrent = isCurrent ?? (() => true);
    bool _closed;

    public const string NotPrepared = "The transfer couldn’t be prepared. Refresh and review it again.";
    public const string NotConfirmed = "The result couldn’t be confirmed. Your exact transfer is saved. Retry it or check the latest projects before clearing it. Clearing does not undo a transfer.";

    public string Account { get; } = account;
    public string Origin { get; } = origin;
    public TeamProjectAdoptionCommand? Pending { get; private set; }
    public TeamProjectAdoptionReceipt? Receipt { get; private set; }
    public string? Message { get; private set; }
    public bool Busy { get; private set; }
    /// <summary>True once this device's saved request was read. Until then a new transfer cannot start.</summary>
    public bool RecoveryLoaded { get; private set; }
    public bool Current => !_closed && _isCurrent();

    public void Close() { _closed = true; Pending = null; Receipt = null; Message = null; RecoveryLoaded = false; }

    void Check() { if (!Current) throw new OperationCanceledException(); }

    void Recover()
    {
        RecoveryLoaded = false;
        var saved = vault.Pending(Account, Origin);
        Check();
        Pending = saved is null ? null : TeamProjectAdoptionCommand.FromJson(saved);
        RecoveryLoaded = true;
    }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    /// <summary>Saves, then sends. <paramref name="canAuthor"/> is checked before saving and again before sending (clean workspace, same review).</summary>
    public Task SendAsync(TeamProjectAdoptionCommand command, Func<bool> canAuthor, DateTimeOffset? now = null) => PerformAsync(async () =>
    {
        var at = now ?? DateTimeOffset.UtcNow;
        Recover();
        var expiry = command.Expires;
        if (Pending is not null || command.Account != Account || command.Origin != Origin || !canAuthor() || expiry <= at || expiry > at.AddMinutes(16)) throw TeamProjectAdoptionValue.Invalid;
        vault.Begin(Account, Origin, command.ToJson()); Check();
        Pending = command;
        if (!canAuthor()) throw TeamProjectAdoptionValue.Invalid;
        await FinishAsync(command).ConfigureAwait(false);
    });

    public Task RetryAsync()
    {
        var old = Pending;
        if (old is null) return Task.CompletedTask;
        return PerformAsync(async () =>
        {
            Recover();
            if (!old.Equals(Pending)) throw new OperationCanceledException();
            await FinishAsync(old).ConfigureAwait(false);
        });
    }

    public Task ClearAsync(TeamProjectAdoptionCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw new OperationCanceledException();
        vault.Clear(Account, Origin, Pending!.ToJson()); Check();
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync(TeamProjectAdoptionCommand command)
    {
        Check();
        var value = await service.AdoptAsync(command).ConfigureAwait(false); Check();
        if (!value.Command.Equals(command)) throw TeamProjectAdoptionValue.Invalid;
        vault.Clear(Account, Origin, command.ToJson()); Check();
        Receipt = value;
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (!Current || Busy) return;
        Busy = true; Message = null; Receipt = null;
        try { Check(); await action().ConfigureAwait(false); Check(); }
        catch (Exception)
        {
            if (!Current) { Busy = false; return; }
            Message = Pending is null ? NotPrepared : NotConfirmed;
        }
        Busy = false;
    }
}
