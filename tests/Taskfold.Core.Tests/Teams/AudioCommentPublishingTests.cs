using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>
/// Port of the Mac's AudioCommentTaskAdmissionTests (personal targets, namespaces, read and write admission) and the parts of
/// AudioCommentPublishingTests that map to Windows (approval, receipt, closed, status, remote, page, removal, journal, publisher, client).
/// </summary>
public class AudioCommentPublishingTests
{
    const string Account = "ac290000-0000-4000-8000-000000000001", Generation = "ac290000-0000-4000-8000-000000000005", Origin = "https://audio.example";
    const string Zero = "00000000-0000-0000-0000-000000000000";

    static JsonObject TaskRow(string account = Account, string? project = null, string? id = null, string generation = Generation)
        => new() { ["id"] = id ?? Guid.NewGuid().ToString(), ["user_id"] = account, ["title"] = "Keep the original notes", ["task_generation"] = generation, ["project_id"] = project };

    static JsonObject Project(string? id = null, string account = Account, string? team = null, bool archived = false, string? parent = null)
        => new() { ["id"] = id ?? Guid.NewGuid().ToString(), ["user_id"] = account, ["is_archived"] = archived, ["team_id"] = team, ["parent_id"] = parent };

    // ---- task admission (Mac: AudioCommentTaskAdmissionTests)

    [Fact]
    public void InboxAndOwnedProjectTargetsPreserveTheirCompleteSource()
    {
        var inbox = TaskRow(); var project = Project(); var inProject = TaskRow(project: project.Id());
        var first = AudioCommentTaskAdmission.Target(Account, inbox, []);
        Assert.Equal(inbox.Id(), first.TaskId); Assert.Equal(Generation, first.Generation); Assert.Null(first.Project);
        var second = AudioCommentTaskAdmission.Target(Account, inProject, [project]);
        Assert.Equal(project.Id(), second.Project); Assert.NotEqual(first, second);
        var renamed = (JsonObject)inProject.DeepClone(); renamed["title"] = "Changed title only"; renamed["description"] = "Other notes";
        Assert.Equal(second, AudioCommentTaskAdmission.Target(Account, renamed, [project]));
        var heading = (JsonObject)inProject.DeepClone(); heading["is_heading"] = true;
        Assert.Equal(second, AudioCommentTaskAdmission.Target(Account, heading, [project]));
        Assert.Equal("Keep the original notes", inbox.Str("title"));
        var emptyProject = TaskRow(id: inbox.Id()); emptyProject["project_id"] = "";
        Assert.Null(AudioCommentTaskAdmission.Target(Account, emptyProject, []).Project);
    }

    [Fact]
    public void MalformedLegacyForeignAndFutureTaskIdentitiesRefuse()
    {
        var original = TaskRow();
        foreach (var (field, value) in new (string, JsonNode?)[] { ("task_generation", null), ("task_generation", "not-a-generation"), ("task_generation", Zero), ("id", Zero),
                     ("user_id", "another-account"), ("project_id", 1), ("is_heading", "future") })
        {
            var row = (JsonObject)original.DeepClone(); row[field] = value is null ? null : value.DeepClone();
            Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, row, []));
        }
        var accented = (JsonObject)original.DeepClone(); accented["user_id"] = "café";
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target("café", accented, []));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target("", original, []));
    }

    [Fact]
    public void MissingSharedForeignArchivedAndAmbiguousProjectsRefuse()
    {
        var original = Project(); var row = TaskRow(project: original.Id());
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, row, []));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, row, [original, original]));
        foreach (var (field, value) in new (string, JsonNode)[] { ("user_id", "other"), ("team_id", Guid.NewGuid().ToString()), ("is_archived", true), ("is_archived", "future") })
        {
            var changed = (JsonObject)original.DeepClone(); changed[field] = value.DeepClone();
            Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, row, [changed]));
        }
        var parent = Project(); parent["is_archived"] = true; var child = (JsonObject)original.DeepClone(); child["parent_id"] = parent.Id();
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, row, [parent, child]));
    }

    [Fact]
    public void GenerationAndProjectMovesSelectADifferentRecordingTarget()
    {
        var first = TaskRow(); var project = Project(); var restored = (JsonObject)first.DeepClone(); restored["task_generation"] = Guid.NewGuid().ToString();
        var baseline = AudioCommentTaskAdmission.Target(Account, first, []);
        Assert.NotEqual(baseline, AudioCommentTaskAdmission.Target(Account, restored, []));
        var moved = (JsonObject)first.DeepClone(); moved["project_id"] = project.Id();
        Assert.NotEqual(baseline, AudioCommentTaskAdmission.Target(Account, moved, [project]));
    }

    [Fact]
    public void AppIdentitiesCannotShareAPrivateAudioDirectory()
    {
        var production = AudioCommentTaskAdmission.ApplicationDirectory("com.example.taskfold"); var test = AudioCommentTaskAdmission.ApplicationDirectory("com.example.taskfold.test");
        Assert.NotEqual(production, test); Assert.DoesNotContain("com.example", production, StringComparison.Ordinal); Assert.DoesNotContain("/", production, StringComparison.Ordinal);
        Assert.Equal(production, AudioCommentTaskAdmission.ApplicationDirectory("com.example.taskfold"));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.ApplicationDirectory(""));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.ApplicationDirectory("a\0b"));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.ApplicationDirectory(new string('a', 257)));
    }

    [Fact]
    public void LocalAndDistinctServersHaveIndependentNonPathNamespaces()
    {
        Assert.Equal("local-v1", AudioCommentTaskAdmission.StorageDirectory(null));
        var one = AudioCommentTaskAdmission.StorageDirectory("https://one.example"); var two = AudioCommentTaskAdmission.StorageDirectory("https://two.example");
        Assert.NotEqual(one, two); Assert.DoesNotContain("example", one, StringComparison.Ordinal); Assert.DoesNotContain("/", one, StringComparison.Ordinal); Assert.StartsWith("origin-v1-", one);
        foreach (var bad in new[] { "http://one.example", "https://user@one.example", "https://one.example/path", "https://one.example/?q=1", "https://one.example#x", "https://one.example/", "not a url", "https://" })
            Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.StorageDirectory(bad));
    }

    sealed class Boundary
    {
        public readonly Dictionary<string, TaskFileGrant> Grants = [];
        public readonly HashSet<string> Known = [];
        public bool Belongs = true, Teams = true;
    }

    static AudioCommentTarget Read(JsonObject task, IReadOnlyList<JsonObject> projects, Boundary b, string origin = Origin)
        => AudioCommentReadAdmission.Target(Account, origin, task, projects, b.Belongs, b.Grants, b.Known, b.Teams);

    [Fact]
    public void TeamViewerCanReadArchivedRecordingWithoutDraftOrRemovalRights()
    {
        var team = Guid.NewGuid().ToString(); var project = Project(account: "someone-else", team: team, archived: true); var task = TaskRow(account: "someone-else", project: project.Id());
        var b = new Boundary(); b.Grants[project.Id()] = new TaskFileGrant(project.Id(), team, "viewer"); b.Known.Add(task.Id());
        var target = Read(task, [project], b);
        Assert.Equal(project.Id(), target.Project);
        Assert.False(AudioCommentReadAdmission.MayRemove(Guid.NewGuid().ToString(), Account, target, [project], "viewer", teamWritable: false));
        Assert.False(AudioCommentReadAdmission.MayRemove(Account, Account, target, [project], "viewer", teamWritable: false));
        Assert.False(AudioCommentTaskAdmissionOffered(task, project));
        Assert.Throws<AudioCommentException>(() => AudioCommentTaskAdmission.Target(Account, task, [project]));
    }

    static bool AudioCommentTaskAdmissionOffered(JsonObject task, JsonObject project) => AudioCommentTaskAdmission.RecordingOffered(task, [project], new TeamFeatureFlags());

    [Fact]
    public void ReadAdmissionRejectsDisabledMissingAndForeignTeamBoundaries()
    {
        var team = Guid.NewGuid().ToString(); var project = Project(account: "other", team: team); var task = TaskRow(account: "other", project: project.Id());
        Boundary Good() { var b = new Boundary(); b.Grants[project.Id()] = new TaskFileGrant(project.Id(), team, "editor"); b.Known.Add(task.Id()); return b; }
        Assert.Equal(project.Id(), Read(task, [project], Good()).Project);
        var disabled = Good(); disabled.Teams = false; Assert.Throws<AudioCommentException>(() => Read(task, [project], disabled));
        var foreign = Good(); foreign.Belongs = false; Assert.Throws<AudioCommentException>(() => Read(task, [project], foreign));
        var missing = Good(); missing.Grants.Clear(); Assert.Throws<AudioCommentException>(() => Read(task, [project], missing));
        var undelivered = Good(); undelivered.Known.Clear(); Assert.Throws<AudioCommentException>(() => Read(task, [project], undelivered));
        var role = Good(); role.Grants[project.Id()] = new TaskFileGrant(project.Id(), team, "owner"); Assert.Throws<AudioCommentException>(() => Read(task, [project], role));
        Assert.Throws<AudioCommentException>(() => Read(task, [project], Good(), "http://audio.example"));
        Assert.Throws<AudioCommentException>(() => Read(task, [project, project], Good()));
        var heading = (JsonObject)task.DeepClone(); heading["is_heading"] = true; Assert.Throws<AudioCommentException>(() => Read(heading, [project], Good()));
    }

    [Fact]
    public void LegacyCollaboratorReadsWithoutBecomingOwner()
    {
        var project = Project(account: "owner-account"); var task = TaskRow(account: "owner-account", project: project.Id());
        var b = new Boundary(); b.Grants[project.Id()] = new TaskFileGrant(project.Id(), "", "collaborator");
        var target = Read(task, [project], b);
        Assert.Equal(project.Id(), target.Project);
        Assert.False(AudioCommentReadAdmission.MayRemove(null, Account, target, [project]));
        Assert.False(AudioCommentReadAdmission.MayRemove(Guid.NewGuid().ToString(), Account, target, [project]));
        b.Known.Add(task.Id()); Assert.Throws<AudioCommentException>(() => Read(task, [project], b));
    }

    [Fact]
    public void OwnedProjectAlsoRequiresCurrentBoundaryWhileOwnInboxDoesNot()
    {
        var inbox = TaskRow(); var none = new Boundary { Belongs = false };
        Assert.Null(Read(inbox, [], none).Project);
        var project = Project(); var task = TaskRow(project: project.Id());
        Assert.Throws<AudioCommentException>(() => Read(task, [project], none));
        var b = new Boundary(); b.Grants[project.Id()] = new TaskFileGrant(project.Id(), "", "owner");
        Assert.Equal(project.Id(), Read(task, [project], b).Project);
        var foreignOwner = Project(account: "other"); var foreignTask = TaskRow(account: "other", project: foreignOwner.Id());
        b.Grants[foreignOwner.Id()] = new TaskFileGrant(foreignOwner.Id(), "", "owner");
        Assert.Throws<AudioCommentException>(() => Read(foreignTask, [foreignOwner], b));
        var foreignInbox = TaskRow(account: "other"); Assert.Throws<AudioCommentException>(() => Read(foreignInbox, [], b));
        Assert.True(AudioCommentReadAdmission.MayRemove(Account, Account, Read(task, [project], b), [project]));
    }

    [Fact]
    public void TeamRecordingGateAndCurrentBoundaryAreRequired()
    {
        var team = Guid.NewGuid().ToString(); var project = Project(account: "other", team: team); var task = TaskRow(account: "other", project: project.Id());
        var grant = new TaskFileGrant(project.Id(), team, "editor");
        Assert.True(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(false, true, false, grant, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, false, false, grant, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, true, grant, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, null, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant, false, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant, true, true, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant, true, false, false));
        Assert.True(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant with { Role = "manager" }, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant with { Role = "viewer" }, true, false, true));
        Assert.False(AudioCommentWriteAdmission.TeamWritable(true, true, false, grant with { Role = "collaborator" }, true, false, true));
        // The shipped Windows switches keep team recording hidden even for an editor.
        Assert.False(TeamFeatureFlags.Current.TeamAudioPublishingEnabled);
        Assert.False(AudioCommentTaskAdmission.RecordingOffered(task, [project]));
        Assert.True(AudioCommentTaskAdmission.RecordingOffered(TaskRow(), []));
        Assert.True(AudioCommentTaskAdmission.RecordingOffered(TaskRow(project: Project().Id()), [Project()]));
        Assert.True(AudioCommentTaskAdmission.RecordingOffered(task, [project], new TeamFeatureFlags { TeamAudioPublishingEnabled = true }));
        Assert.False(AudioCommentTaskAdmission.RecordingOffered(TaskRow(), [], new TeamFeatureFlags { AudioDraftsEnabled = false }));
    }

    [Fact]
    public void TeamRecordingWritersUseCurrentRoleInsteadOfTaskCreator()
    {
        var team = Guid.NewGuid().ToString(); var project = Project(account: "creator", team: team); var task = TaskRow(account: "creator", project: project.Id());
        var b = new Boundary(); b.Grants[project.Id()] = new TaskFileGrant(project.Id(), team, "editor"); b.Known.Add(task.Id());
        AudioCommentTarget Write(bool enabled = true, bool paused = false, bool canSend = true, bool archived = false, bool active = true, JsonObject? row = null, JsonObject? p = null)
            => AudioCommentWriteAdmission.Target(Account, Origin, row ?? task, [p ?? project], b.Belongs, b.Grants, b.Known, true, enabled, paused, canSend, archived, active);
        Assert.Equal(project.Id(), Write().Project);
        Assert.Throws<AudioCommentException>(() => Write(enabled: false));
        Assert.Throws<AudioCommentException>(() => Write(paused: true));
        var archivedRow = (JsonObject)project.DeepClone(); archivedRow["is_archived"] = true;
        Assert.Throws<AudioCommentException>(() => Write(p: archivedRow));
        var heading = (JsonObject)task.DeepClone(); heading["is_heading"] = true;
        Assert.Throws<AudioCommentException>(() => Write(row: heading));
        var unbound = TaskRow(account: "creator", project: project.Id());
        Assert.Throws<AudioCommentException>(() => Write(row: unbound));
        var personalFallback = TaskRow();
        Assert.Throws<AudioCommentException>(() => Write(row: personalFallback));
        b.Grants[project.Id()] = new TaskFileGrant(project.Id(), team, "viewer");
        Assert.Throws<AudioCommentException>(() => Write());
    }

    [Fact]
    public void TeamRemovalRequiresCurrentAuthorOrManagerAndIndependentGate()
    {
        var team = Guid.NewGuid().ToString(); var project = Project(account: "creator", team: team);
        var target = new AudioCommentTarget(Guid.NewGuid().ToString(), Generation, project.Id());
        Assert.True(AudioCommentReadAdmission.MayRemove(Account, Account, target, [project], "editor", teamWritable: true));
        Assert.True(AudioCommentReadAdmission.MayRemove(Guid.NewGuid().ToString(), Account, target, [project], "manager", teamWritable: true));
        Assert.False(AudioCommentReadAdmission.MayRemove(Guid.NewGuid().ToString(), Account, target, [project], "editor", teamWritable: true));
        Assert.False(AudioCommentReadAdmission.MayRemove(null, Account, target, [project], "editor", teamWritable: true));
        Assert.False(AudioCommentReadAdmission.MayRemove(Account, Account, target, [project], "editor", teamWritable: false));
        var archived = (JsonObject)project.DeepClone(); archived["is_archived"] = true;
        Assert.False(AudioCommentReadAdmission.MayRemove(Account, Account, target, [archived], "manager", teamWritable: true));
    }

    // ---- wire

    static readonly AudioCommentTarget Target = new("ac290000-0000-4000-8000-0000000000a1", Generation, "ac290000-0000-4000-8000-0000000000a2");

    static AudioCommentPublication Publication(string caption = "Notes") => new(Account, Target, caption, AudioCommentClip.FromData(M4aBuilder.Valid()).Descriptor,
        "ac290000-0000-4000-8000-0000000000b1", "ac290000-0000-4000-8000-0000000000b2", "ac290000-0000-4000-8000-0000000000b3");

    static JsonObject ReceiptJson(AudioCommentPublication p, string? author = null, string reserved = "2026-11-01T10:00:00Z", string expires = "2026-11-01T10:10:00Z", string published = "2026-11-01T10:05:00.123456Z")
    {
        var o = p.ToJson(); o.Remove("version");
        o["protocol"] = 1; o["author_id"] = author ?? p.Account; o["state"] = "published"; o["reserved_at"] = reserved; o["expires_at"] = expires; o["published_at"] = published;
        return o;
    }

    static byte[] Bytes(JsonNode n) => Encoding.UTF8.GetBytes(n.ToJsonString());

    static JsonObject ApprovalJson(AudioCommentPublication p, DateTimeOffset? expires = null, string kind = "personal")
        => new()
        {
            ["protocol"] = 1, ["account"] = p.Account, ["target"] = p.Target.ToJson(),
            ["audience"] = kind == "personal" ? new JsonObject { ["kind"] = "personal", ["team_id"] = null, ["visibility"] = "personal" }
                : new JsonObject { ["kind"] = "team", ["team_id"] = "ac290000-0000-4000-8000-0000000000c1", ["visibility"] = "private" },
            ["expires_at"] = (expires ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture), ["token"] = new string('a', 64),
        };

    [Fact]
    public void ApprovalRequiresFreshExactIntentBindingAndKnownAudience()
    {
        var p = Publication(); var good = ApprovalJson(p);
        var a = AudioCommentPublicationApproval.Parse(good, p);
        Assert.Equal("personal", a.Kind); Assert.True(a.Permits(p)); Assert.False(a.Permits(Rebuilt(p, "Other")));
        Assert.Equal("People with access to this personal project can listen.", a.AudienceDescription);
        var inbox = new AudioCommentPublication(Account, new AudioCommentTarget(Target.TaskId, Generation, null), "", p.Descriptor);
        Assert.Equal("Only you can access this task.", AudioCommentPublicationApproval.Parse(ApprovalJson(inbox), inbox).AudienceDescription);
        var team = AudioCommentPublicationApproval.Parse(ApprovalJson(p, kind: "team"), p);
        Assert.True(team.IsPrivate); Assert.Contains("private team project", team.AudienceDescription);
        void Bad(Action<JsonObject> change, DateTimeOffset? at = null) { var o = ApprovalJson(p, at); change(o); Assert.Throws<AudioCommentException>(() => AudioCommentPublicationApproval.Parse(o, p)); }
        Bad(o => o["extra"] = 1); Bad(o => o["protocol"] = 2); Bad(o => o["account"] = Zero); Bad(o => o["token"] = new string('A', 64)); Bad(o => o["token"] = "short");
        Bad(o => o["target"] = Target.ToJson().Also(t => t["task_id"] = Zero)); Bad(o => ((JsonObject)o["audience"]!)["kind"] = "world");
        Bad(o => ((JsonObject)o["audience"]!)["visibility"] = "team"); Bad(o => ((JsonObject)o["audience"]!)["extra"] = 1);
        Bad(_ => { }, DateTimeOffset.UtcNow.AddMinutes(-1)); Bad(_ => { }, DateTimeOffset.UtcNow.AddMinutes(12)); Bad(o => o["expires_at"] = "tomorrow");
        // historical proof stays readable after expiry but never permits a send
        var old = AudioCommentPublicationApproval.Restoring(ApprovalJson(p, DateTimeOffset.UtcNow.AddHours(-3)), p);
        Assert.False(old.Permits(p));
    }

    static AudioCommentPublication Rebuilt(AudioCommentPublication p, string caption) => new(p.Account, p.Target, caption, p.Descriptor, p.OperationId, p.CommentId, p.AssetId);

    [Fact]
    public void ReceiptMustMatchIntentExactlyAndKeepOrderedTimes()
    {
        var p = Publication();
        var r = new AudioCommentPublishedReceipt(ReceiptJson(p), p);
        Assert.Equal(p.CommentId, r.Publication.CommentId);
        void Bad(Action<JsonObject> change) { var o = ReceiptJson(p); change(o); Assert.ThrowsAny<AudioCommentException>(() => new AudioCommentPublishedReceipt(o, p)); }
        Bad(o => o["extra"] = 1); Bad(o => o.Remove("asset_id")); Bad(o => o["protocol"] = 2); Bad(o => o["state"] = "reserved"); Bad(o => o["author_id"] = Guid.NewGuid().ToString());
        Bad(o => o["caption"] = "Other"); Bad(o => o["comment_id"] = Guid.NewGuid().ToString()); Bad(o => o["audio"] = Publication().Descriptor.ToJson().Also(a => a["duration_ms"] = 5));
        Bad(o => o["published_at"] = "2026-11-01T09:00:00Z"); Bad(o => o["published_at"] = "2026-11-01T10:30:00Z"); Bad(o => o["expires_at"] = "2026-11-01T09:59:00Z"); Bad(o => o["reserved_at"] = "soon");
        Bad(o => o["caption"] = "Noteś");
    }

    [Fact]
    public void ClosedProofAndStatusEnvelopesAreExact()
    {
        var p = Publication();
        var closed = new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" };
        Assert.Equal("The original publication is closed. Your private recording is preserved.", new AudioCommentPublicationClosed(closed, p).Message);
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "open" }, p));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublicationClosed(closed, Rebuilt(p, "x")));
        Assert.IsType<AudioCommentPublicationStatus.Published>(AudioCommentPublicationStatus.Parse(Bytes(new JsonObject { ["receipt"] = ReceiptJson(p) }), p, false));
        Assert.IsType<AudioCommentPublicationStatus.Closed>(AudioCommentPublicationStatus.Parse(Bytes(new JsonObject { ["closed"] = closed.DeepClone() }), p, false));
        var pending = new JsonObject { ["pending"] = new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "unconfirmed" } };
        Assert.IsType<AudioCommentPublicationStatus.Unconfirmed>(AudioCommentPublicationStatus.Parse(Bytes(pending), p, true));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse(Bytes(pending), p, false));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse(Bytes(new JsonObject { ["receipt"] = ReceiptJson(p), ["closed"] = closed.DeepClone() }), p, true));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse([], p, true));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse(new byte[64001], p, true));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse("{}"u8.ToArray(), p, true));
        Assert.Throws<AudioCommentException>(() => AudioCommentPublicationStatus.Parse("nope"u8.ToArray(), p, true));
    }

    static JsonObject Remote(string comment, string operation, string asset, string? author = Account, string published = "2026-11-01T10:05:00.123456Z", AudioCommentTarget? target = null)
    {
        var p = new AudioCommentPublication(Account, target ?? Target, "Hello", AudioCommentClip.FromData(M4aBuilder.Valid()).Descriptor, operation, comment, asset);
        var o = ReceiptJson(p, published: published); o["author_id"] = author; return o;
    }

    static string N(int i) => $"ac290000-0000-4000-8000-{i:x12}";

    [Fact]
    public void RemoteReadersMayDifferFromAuthorAndListRefusesDuplicatesAndWrongScope()
    {
        var items = new JsonArray(Remote(N(1), N(2), N(3)), Remote(N(4), N(5), N(6), author: null), Remote(N(7), N(8), N(9), author: "ac290000-0000-4000-8000-0000000000ff"));
        var list = AudioCommentRemote.List(Bytes(new JsonObject { ["protocol"] = 1, ["account"] = Account, ["items"] = items }), Account, Target);
        Assert.Equal(3, list.Count); Assert.Null(list[1].Author); Assert.Equal("ac290000-0000-4000-8000-0000000000ff", list[2].Author);
        byte[] Envelope(JsonArray i, string account = Account) => Bytes(new JsonObject { ["protocol"] = 1, ["account"] = account, ["items"] = i });
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)), Remote(N(1), N(12), N(13)))), Account, Target));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)), Remote(N(11), N(2), N(13)))), Account, Target));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)), Remote(N(11), N(12), N(3)))), Account, Target));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)))), Guid.NewGuid().ToString(), Target));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)), null)), Account, Target));
        var elsewhere = new AudioCommentTarget(Guid.NewGuid().ToString(), Generation, null);
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Remote(N(1), N(2), N(3)))), Account, elsewhere));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(Enumerable.Range(1, 21).Select(i => (JsonNode?)Remote(N(i * 10), N(i * 10 + 1), N(i * 10 + 2))).ToArray())), Account, Target));
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(new byte[640_001], Account, Target));
        var badAuthor = Remote(N(1), N(2), N(3)); badAuthor["author_id"] = "not-a-uuid";
        Assert.Throws<AudioCommentException>(() => AudioCommentRemote.List(Envelope(new JsonArray(badAuthor)), Account, Target));
    }

    [Fact]
    public void PagesKeepMicrosecondCursorsAndBindThemToReaderAndTarget()
    {
        var rows = Enumerable.Range(1, 20).Select(i => (JsonNode?)Remote(N(i * 10), N(i * 10 + 1), N(i * 10 + 2), published: $"2026-11-01T10:05:{i:00}.123456Z")).ToArray();
        byte[] Page(JsonNode? next, JsonNode?[]? items = null) => Bytes(new JsonObject { ["protocol"] = 1, ["account"] = Account, ["items"] = new JsonArray((items ?? rows).Select(i => i?.DeepClone()).ToArray()), ["next"] = next?.DeepClone() });
        var next = new JsonObject { ["published_at"] = "2026-11-01T10:05:20.123456Z", ["comment_id"] = N(200) };
        var page = new AudioCommentPage(Page(next), Account, Target, null);
        Assert.Equal(20, page.Items.Count); Assert.Equal("2026-11-01T10:05:20.123456Z", page.Next!.PublishedAt);
        Assert.Equal("2026-11-01T10:05:20.123456Z", page.Next.ToJson()["published_at"]!.ToString());
        Assert.Null(new AudioCommentPage(Page(null, rows[..3]), Account, Target, null).Next);
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(next, rows[..3]), Account, Target, null));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(new JsonObject { ["published_at"] = "2026-11-01T10:05:20.123457Z", ["comment_id"] = N(200) }), Account, Target, null));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(new JsonObject { ["published_at"] = "2026-11-01 10:05:20", ["comment_id"] = N(200) }), Account, Target, null));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(new JsonObject { ["published_at"] = "2026-11-01T10:05:20.1234567Z", ["comment_id"] = N(200) }), Account, Target, null));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(next), Account, Target, page.Next));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(null), Account, new AudioCommentTarget(Guid.NewGuid().ToString(), Generation, null), page.Next));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(null), Guid.NewGuid().ToString(), Target, page.Next));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Bytes(new JsonObject { ["protocol"] = 1, ["account"] = Account, ["items"] = new JsonArray() }), Account, Target, null));
        Assert.Throws<AudioCommentException>(() => new AudioCommentPage(Page(5), Account, Target, null));
    }

    [Fact]
    public void RemovalMustNameThisCommentAndOperation()
    {
        var remote = new AudioCommentRemote(Remote(N(1), N(2), N(3)), Account, Target);
        byte[] Body(string state = "retired", string? comment = null) => Bytes(new JsonObject { ["protocol"] = 1, ["account"] = Account, ["operation_id"] = N(2), ["comment_id"] = comment ?? N(1), ["state"] = state });
        Assert.Equal(N(1), new AudioCommentRemoteRemoval(Body(), remote).CommentId);
        Assert.Equal(N(2), new AudioCommentRemoteRemoval(Body("purged"), remote).OperationId);
        Assert.Throws<AudioCommentException>(() => new AudioCommentRemoteRemoval(Body("pending"), remote));
        Assert.Throws<AudioCommentException>(() => new AudioCommentRemoteRemoval(Body(comment: N(99)), remote));
        Assert.Throws<AudioCommentException>(() => new AudioCommentRemoteRemoval([], remote));
        Assert.Throws<AudioCommentException>(() => new AudioCommentRemoteRemoval("{}"u8.ToArray(), remote));
    }

    // ---- journal and publisher

    static AudioCommentJournal Journal(string caption = "Notes")
    {
        var clip = AudioCommentClip.FromData(M4aBuilder.Valid());
        return AudioCommentJournal.Create(Origin, new AudioCommentPublication(Account, Target, caption, clip.Descriptor), clip);
    }

    [Fact]
    public void PendingPublicationSurvivesRelaunchWithoutChangingIntentOrAudio()
    {
        var j = Journal(); var back = AudioCommentJournal.Deserialize(j.Serialize(), Account, Origin);
        Assert.True(back.Publication.SameIntent(j.Publication)); Assert.Equal(j.Clip!.Data, back.Clip!.Data); Assert.True(back.IsPending);
        Assert.Equal((j.Source, j.Revision), (back.Source, back.Revision));
        var settled = j.Confirmed(new AudioCommentPublishedReceipt(ReceiptJson(j.Publication), j.Publication));
        var again = AudioCommentJournal.Deserialize(settled.Serialize(), Account, Origin);
        Assert.Null(again.Clip); Assert.NotNull(again.Receipt); Assert.True(again.IsResolved);
        var retained = AudioCommentJournal.Deserialize(j.Confirmed(new AudioCommentPublishedReceipt(ReceiptJson(j.Publication), j.Publication), retainingAudio: true).Serialize(), Account, Origin);
        Assert.NotNull(retained.Clip); Assert.Null(retained.ReleasingAudio().Clip);
        var closed = j.Closed(new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = j.Publication.ToJson(), ["state"] = "closed" }, j.Publication));
        Assert.NotNull(AudioCommentJournal.Deserialize(closed.Serialize(), Account, Origin).ClosedProof);
        Assert.Throws<AudioCommentException>(() => closed.Confirmed(new AudioCommentPublishedReceipt(ReceiptJson(j.Publication), j.Publication)));
        Assert.Throws<AudioCommentException>(() => settled.Closed(closed.ClosedProof!));
        Assert.Throws<AudioCommentException>(() => j.ReleasingAudio());
    }

    [Fact]
    public void PendingPublicationRefusesChangedAudioOrDescriptor()
    {
        var j = Journal(); var o = Rec.ParseObject(Encoding.UTF8.GetString(j.Serialize()));
        var flipped = j.Clip!.Data.ToArray(); flipped[^1] ^= 1;
        void Bad(Action<JsonObject> change, string? account = null, string? origin = null) { var c = (JsonObject)o.DeepClone(); change(c); Assert.ThrowsAny<Exception>(() => AudioCommentJournal.Deserialize(Encoding.UTF8.GetBytes(c.ToJsonString()), account ?? Account, origin ?? Origin)); }
        Bad(c => c["audio"] = Convert.ToBase64String(flipped)); Bad(c => c["audio"] = "!!"); Bad(c => c["audio"] = "");
        Bad(c => ((JsonObject)c["intent"]!)["audio"] = j.Publication.Descriptor.ToJson().Also(a => a["sha256"] = new string('0', 64)));
        Bad(_ => { }, account: Guid.NewGuid().ToString()); Bad(_ => { }, origin: "https://other.example");
        Bad(c => c["format"] = "taskfold-audio-publication-v1"); Bad(c => c["extra"] = 1); Bad(c => c.Remove("closed")); Bad(c => c["source"] = Zero);
        Bad(c => c["receipt"] = ReceiptJson(j.Publication).Also(r => r["caption"] = "x")); Bad(c => c["approval"] = new JsonObject());
        Assert.Throws<AudioCommentException>(() => AudioCommentJournal.Deserialize([], Account, Origin));
        Assert.Throws<AudioCommentException>(() => AudioCommentJournal.Deserialize(new byte[AudioCommentJournal.MaximumStoredBytes + 1], Account, Origin));
    }

    sealed class Server : IAudioPublishingTransport
    {
        public readonly List<string> Calls = [];
        public int Fail;
        public bool Close, LoseAnswer, NoApply;
        public AudioCommentPublishedReceipt? Held;
        public Func<AudioCommentPublication, Task>? BeforeReply;

        public async Task<AudioCommentPublicationApproval> ReviewAsync(AudioCommentPublication p, CancellationToken ct)
        {
            Calls.Add("review");
            return AudioCommentPublicationApproval.Parse(ApprovalJson(p), p);
        }

        public async Task<AudioCommentPublishedReceipt> PublishAsync(AudioCommentPublication p, byte[] audio, AudioCommentPublicationApproval? approval, CancellationToken ct)
        {
            Calls.Add("publish:" + p.OperationId + ":" + (approval is null ? "-" : "approved"));
            Assert.Equal(p.Descriptor.ByteCount, audio.Length);
            if (BeforeReply is not null) await BeforeReply(p);
            if (Close) throw new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" }, p);
            if (!NoApply) Held ??= new AudioCommentPublishedReceipt(ReceiptJson(p), p);
            if (Fail > 0) { Fail--; throw new BackendException(BackendErrorKind.Unconfirmed, AudioCommentClient.PublishUnconfirmed); }
            return Held ?? new AudioCommentPublishedReceipt(ReceiptJson(p), p);
        }

        public async Task<AudioCommentPublicationStatus> ResolveAsync(AudioCommentPublication p, bool close, CancellationToken ct)
        {
            Calls.Add("resolve:" + (close ? "close" : "check"));
            if (Held is { } h) return new AudioCommentPublicationStatus.Published(h);
            if (close) return new AudioCommentPublicationStatus.Closed(new AudioCommentPublicationClosed(new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" }, p));
            return new AudioCommentPublicationStatus.Unconfirmed();
        }
    }

    static (AudioCommentPublisher Publisher, Server Server, MemoryAudioJournalStore Store) Rig(bool review = true, bool allows = true)
    {
        var store = new MemoryAudioJournalStore(); var server = new Server();
        return (new AudioCommentPublisher(store, server, Account, Origin, allows, review), server, store);
    }

    static AudioCommentClip TheClip { get; } = AudioCommentClip.FromData(M4aBuilder.Valid());

    [Fact]
    public async Task PublisherSavesBeforeSendingAndRequiresAudienceReview()
    {
        var (pub, server, store) = Rig();
        var j = pub.Prepare(Target, "Notes", TheClip, "ac290000-0000-4000-8000-0000000000d1", "ac290000-0000-4000-8000-0000000000d2");
        Assert.Single(store.All()); Assert.Empty(server.Calls);
        var e = await Assert.ThrowsAsync<AudioCommentException>(() => pub.PublishAsync(j));
        Assert.Equal("Review who can listen before publishing. Your private recording is preserved.", e.Message); Assert.Empty(server.Calls);
        await pub.ReviewAudienceAsync(j);
        Assert.Equal(new[] { "review" }, server.Calls); Assert.NotNull(pub.ReviewedApproval);
        await pub.PublishAsync(j);
        Assert.Equal(AudioPublicationState.Published, pub.State);
        Assert.EndsWith(":approved", server.Calls[^1]);
        var saved = pub.Journals().Single();
        Assert.NotNull(saved.Receipt); Assert.NotNull(saved.Approval); Assert.Null(saved.Clip);
        // already published: reopening and publishing again sends nothing more
        var count = server.Calls.Count;
        await pub.ReviewAudienceAsync(pub.Prepare(Target, "Notes", TheClip, j.Source, j.Revision));
        Assert.Equal(AudioPublicationState.Published, pub.State); Assert.Equal(count, server.Calls.Count);
    }

    [Fact]
    public async Task UnconfirmedSendKeepsTheSameOperationAndRetryDoesNotMintAnother()
    {
        var (pub, server, _) = Rig(); server.Fail = 1;
        var j = pub.Prepare(Target, "Exact  caption ", TheClip, N(51), N(52));
        await pub.ReviewAudienceAsync(j);
        await Assert.ThrowsAsync<BackendException>(() => pub.PublishAsync(j));
        Assert.Equal(AudioPublicationState.Unconfirmed, pub.State);
        var pending = pub.Journals().Single(); Assert.True(pending.IsPending); Assert.NotNull(pending.Approval); Assert.NotNull(pending.Clip);
        await pub.RetryAsync(pending);
        Assert.Equal(AudioPublicationState.Published, pub.State);
        var sends = server.Calls.Where(c => c.StartsWith("publish")).ToList();
        Assert.Equal(2, sends.Count); Assert.Single(sends.Distinct());
        Assert.Single(pub.Journals());
        Assert.Equal("Exact  caption ", pub.Journals().Single().Publication.Caption);
    }

    [Fact]
    public async Task AnotherVersionIsRefusedWhileAnEarlierOneIsUnconfirmed()
    {
        var (pub, server, _) = Rig(); server.Fail = 1;
        var j = pub.Prepare(Target, "One", TheClip, N(61), N(62));
        await pub.ReviewAudienceAsync(j);
        await Assert.ThrowsAsync<BackendException>(() => pub.PublishAsync(j));
        var e = Assert.Throws<AudioCommentException>(() => pub.Prepare(Target, "Two", TheClip, N(61), N(63)));
        Assert.StartsWith("An earlier version is still awaiting confirmation", e.Message);
        Assert.Throws<AudioCommentException>(() => pub.Prepare(Target, "Different", TheClip, N(61), N(62)));
        Assert.Throws<AudioCommentException>(() => pub.Prepare(new AudioCommentTarget(Target.TaskId, Target.Generation, null), "One", TheClip, N(61), N(62)));
    }

    [Fact]
    public async Task ClosedAnswerSettlesTheJournalWithoutPublishing()
    {
        var (pub, server, _) = Rig(); server.Close = true;
        var j = pub.Prepare(Target, "Notes", TheClip, N(71), N(72));
        await pub.ReviewAudienceAsync(j); await pub.PublishAsync(j);
        Assert.Equal(AudioPublicationState.Closed, pub.State);
        var saved = pub.Journals().Single(); Assert.NotNull(saved.ClosedProof); Assert.Null(saved.Receipt); Assert.NotNull(saved.Clip);
        var count = server.Calls.Count;
        await pub.RetryAsync(saved);
        Assert.Equal(count, server.Calls.Count);
    }

    [Fact]
    public async Task CheckAndCloseUseMetadataOnlyAndNeverResendTheAudio()
    {
        var (pub, server, _) = Rig(); server.Fail = 1; server.NoApply = true;
        var j = pub.Prepare(Target, "Notes", TheClip, N(81), N(82));
        await pub.ReviewAudienceAsync(j);
        await Assert.ThrowsAsync<BackendException>(() => pub.PublishAsync(j));
        await pub.CheckAsync(pub.Journals().Single());
        Assert.Equal(AudioPublicationState.Unconfirmed, pub.State); Assert.True(pub.Journals().Single().IsPending);
        Assert.Equal("resolve:check", server.Calls[^1]);
        await pub.CheckAsync(pub.Journals().Single(), closing: true);
        Assert.Equal(AudioPublicationState.Closed, pub.State); Assert.Equal("resolve:close", server.Calls[^1]);
        Assert.NotNull(pub.Journals().Single().ClosedProof);
        Assert.Single(server.Calls.Where(c => c.StartsWith("publish")));
        // a reply that finds the comment published keeps the audio for the user and records the receipt
        var (second, other, _) = Rig(); other.Fail = 1;
        var j2 = second.Prepare(Target, "Notes", TheClip, N(91), N(92)); await second.ReviewAudienceAsync(j2);
        await Assert.ThrowsAsync<BackendException>(() => second.PublishAsync(j2));
        await second.CheckAsync(second.Journals().Single());
        Assert.Equal(AudioPublicationState.Published, second.State);
        var kept = second.Journals().Single(); Assert.NotNull(kept.Receipt); Assert.NotNull(kept.Clip);
    }

    [Fact]
    public async Task PublishingSwitchOffNeverSendsAndWithoutReviewOnlyWhenNotRequired()
    {
        var (off, server, _) = Rig(allows: false);
        var j = off.Prepare(Target, "Notes", TheClip, N(101), N(102));
        await Assert.ThrowsAsync<OperationCanceledException>(() => off.ReviewAudienceAsync(j));
        await Assert.ThrowsAsync<OperationCanceledException>(() => off.PublishAsync(j));
        Assert.Empty(server.Calls);
        var (open, s2, _) = Rig(review: false);
        var j2 = open.Prepare(Target, "Notes", TheClip, N(111), N(112));
        await open.PublishAsync(j2);
        Assert.Equal(AudioPublicationState.Published, open.State); Assert.EndsWith(":-", s2.Calls[^1]);
    }

    [Fact]
    public async Task ExpiredSavedReviewBlocksTheSendAndLeavesRecordingPreserved()
    {
        var (pub, server, store) = Rig();
        var j = pub.Prepare(Target, "Notes", TheClip, N(121), N(122));
        var stale = AudioCommentPublicationApproval.Restoring(ApprovalJson(j.Publication, DateTimeOffset.UtcNow.AddHours(-1)), j.Publication);
        var o = Rec.ParseObject(Encoding.UTF8.GetString(j.Serialize())); o["approval"] = stale.Record.DeepClone();
        store.Write(j.Publication.OperationId, Encoding.UTF8.GetBytes(o.ToJsonString()));
        var saved = pub.Journals().Single();
        var e = await Assert.ThrowsAsync<AudioCommentException>(() => pub.RetryAsync(saved));
        Assert.StartsWith("The saved audience review expired or is missing.", e.Message);
        Assert.Empty(server.Calls.Where(c => c.StartsWith("publish")));
        Assert.NotNull(pub.Journals().Single().Clip);
    }

    [Fact]
    public void UnreadableOrMisfiledJournalsThrowRatherThanLookAbsent()
    {
        var store = new MemoryAudioJournalStore(); var pub = new AudioCommentPublisher(store, new Server(), Account, Origin);
        store.Write(N(131), "garbage"u8.ToArray());
        Assert.Throws<AudioCommentException>(() => pub.Journals());
        var clean = new MemoryAudioJournalStore(); var j = Journal(); clean.Write(N(132), j.Serialize());
        Assert.Throws<AudioCommentException>(() => new AudioCommentPublisher(clean, new Server(), Account, Origin).Journals());
    }

    [Fact]
    public void EncryptedFileStoreRoundTripsAndRefusesTamperingAndMovedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "taskfold-audio-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keys = new FileSecretVault(Path.Combine(root, "keys"), new PlainSecretProtector());
            var store = new FileAudioJournalStore(root, keys, Account, Origin); var pub = new AudioCommentPublisher(store, new Server(), Account, Origin);
            var j = pub.Prepare(Target, "Private caption", TheClip, N(141), N(142));
            var file = Directory.EnumerateFiles(root, "*.taskfoldaudio", SearchOption.AllDirectories).Single();
            var raw = File.ReadAllBytes(file);
            Assert.DoesNotContain("Private caption", Encoding.UTF8.GetString(raw));
            Assert.Equal(j.Publication.OperationId, pub.Journals().Single().Publication.OperationId);
            var moved = Path.Combine(Path.GetDirectoryName(file)!, N(143) + ".taskfoldaudio"); File.Copy(file, moved);
            Assert.ThrowsAny<Exception>(() => pub.Journals()); File.Delete(moved);
            raw[20] ^= 1; File.WriteAllBytes(file, raw);
            Assert.Throws<AudioCommentException>(() => pub.Journals());
            Assert.Throws<AudioCommentException>(() => new FileAudioJournalStore(root, keys, "not-an-account", Origin));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- client

    static (Fx Fx, CloudTransport Transport) Client() { var fx = new Fx(); return (fx, new CloudTransport(fx.Backend, fx.Http)); }

    static AudioCommentTarget Own => new(Guid.NewGuid().ToString(), Generation, null);

    [Fact]
    public async Task ListAndPageSendTheMacBodiesAndParseTheAnswers()
    {
        var (fx, transport) = Client(); await using var _ = fx; using var __ = transport;
        var target = new AudioCommentTarget(Target.TaskId, Generation, Target.Project);
        var item = Remote(N(1), N(2), N(3), target: target); item["account"] = Fx.Account; item["author_id"] = Fx.Account;
        fx.Http.Reply("POST", "/functions/v1/audio-comments?action=list", 200, new JsonObject { ["protocol"] = 1, ["account"] = Fx.Account, ["items"] = new JsonArray(item.DeepClone()) }.ToJsonString());
        var client = new AudioCommentClient(fx.Backend, transport);
        Assert.Single(await client.ListAsync(target));
        var request = fx.Http.Requests.Last();
        Assert.Equal("https://example.test/functions/v1/audio-comments?action=list", request.Url);
        Assert.Equal(Rec.Text(target.ToJson()), request.Body);
        Assert.Equal("no-store", request.Header("Cache-Control")); Assert.Equal("identity", request.Header("Accept-Encoding"));
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/audio-comments?action=page", 200, new JsonObject { ["protocol"] = 1, ["account"] = Fx.Account, ["items"] = new JsonArray(item.DeepClone()), ["next"] = null }.ToJsonString());
        Assert.Null((await client.PageAsync(target, null)).Next);
        Assert.Equal("""{"target":""" + Rec.Text(target.ToJson()) + ""","after":null}""", fx.Http.Requests.Last().Body);
        var cursor = new AudioCommentPageCursor(new JsonObject { ["published_at"] = "2026-11-01T10:05:00.123456Z", ["comment_id"] = N(1) }, Fx.Account, target);
        await client.PageAsync(target, cursor);
        Assert.Contains("\"after\":{\"published_at\":\"2026-11-01T10:05:00.123456Z\",\"comment_id\":\"" + N(1) + "\"}", fx.Http.Requests.Last().Body);
    }

    [Fact]
    public async Task ReadFailuresUseTheMacWording()
    {
        var (fx, transport) = Client(); await using var _ = fx; using var __ = transport;
        var client = new AudioCommentClient(fx.Backend, transport); var target = Own;
        foreach (var (status, message, kind) in new[] { (403, AudioCommentReadAdmission.Unavailable, BackendErrorKind.Rejected), (404, AudioCommentReadAdmission.Unavailable, BackendErrorKind.Rejected),
                     (500, AudioCommentClient.ReadFailed, BackendErrorKind.Transient), (429, AudioCommentClient.ReadFailed, BackendErrorKind.Transient), (400, AudioCommentClient.ReadFailed, BackendErrorKind.Transient) })
        {
            fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=list", status, "{}");
            var e = await Assert.ThrowsAsync<BackendException>(() => client.ListAsync(target));
            Assert.Equal((message, kind), (e.Message, e.Kind));
        }
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=list", 200, """{"protocol":2}""");
        await Assert.ThrowsAsync<AudioCommentException>(() => client.ListAsync(target));
    }

    [Fact]
    public async Task DownloadChecksContentTypeHeaderDigestSizeAndDecodedDuration()
    {
        var (fx, transport) = Client(); await using var _ = fx; using var __ = transport;
        var bytes = M4aBuilder.Valid(); var clip = AudioCommentClip.FromData(bytes);
        var p = new AudioCommentPublication(Fx.Account, Target, "x", clip.Descriptor, N(1), N(2), N(3));
        var row = ReceiptJson(p); var remote = new AudioCommentRemote(row, Fx.Account, Target);
        HttpResponseMessage Answer(byte[] body, string type = "audio/mp4", string? digest = null)
        {
            var m = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            m.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type); m.Headers.TryAddWithoutValidation("X-Audio-SHA256", digest ?? clip.Descriptor.Sha256); return m;
        }
        var client = new AudioCommentClient(fx.Backend, transport);
        fx.Http.On(r => r.Is("POST", "/functions/v1/audio-comments?action=download"), (_, _) => Task.FromResult(Answer(bytes)));
        var got = await client.DownloadAsync(remote);
        Assert.Equal(bytes, got.Data); Assert.Equal("{\"comment_id\":\"" + N(2) + "\"}", fx.Http.Requests.Last().Body);
        foreach (var bad in new[] { Answer(bytes, "audio/mpeg"), Answer(bytes, digest: new string('0', 64)), Answer(bytes[..^1]), Answer(new byte[bytes.Length]) })
        {
            fx.Http.Clear(); fx.Http.On(r => r.Is("POST", "/functions/v1/audio-comments?action=download"), (_, _) => Task.FromResult(bad));
            await Assert.ThrowsAsync<AudioCommentException>(() => client.DownloadAsync(remote));
        }
        // a decoder that measures a duration more than a second from the descriptor's refuses; one within a second is accepted
        var wide = new AudioCommentPublication(Fx.Account, Target, "x", new AudioCommentDescriptor(bytes.Length, 2060, clip.Descriptor.Sha256), N(1), N(2), N(3));
        var wideRemote = new AudioCommentRemote(ReceiptJson(wide), Fx.Account, Target);
        fx.Http.Clear(); fx.Http.On(r => r.Is("POST", "/functions/v1/audio-comments?action=download"), (_, _) => Task.FromResult(Answer(bytes)));
        var far = new AudioCommentClient(fx.Backend, transport, new FixedDecoder(AudioCommentClip.Decoded(bytes, 70)));
        await Assert.ThrowsAsync<AudioCommentException>(() => far.DownloadAsync(wideRemote));
        var near = new AudioCommentClient(fx.Backend, transport, new FixedDecoder(AudioCommentClip.Decoded(bytes, 1500)));
        Assert.Equal(bytes, (await near.DownloadAsync(wideRemote)).Data);
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=download", 404, "{}");
        Assert.Equal(AudioCommentReadAdmission.Unavailable, (await Assert.ThrowsAsync<BackendException>(() => client.DownloadAsync(remote))).Message);
    }

    sealed class FixedDecoder(AudioCommentClip clip) : IAudioDecoder
    {
        public Task<AudioCommentClip> ValidateAsync(byte[] data, CancellationToken ct = default) => Task.FromResult(clip);
    }

    [Fact]
    public async Task PublishReviewResolveAndRemoveSendTheMacBodiesAndMapFailures()
    {
        var (fx, transport) = Client(); await using var _ = fx; using var __ = transport;
        var bytes = M4aBuilder.Valid(); var clip = AudioCommentClip.FromData(bytes);
        var p = new AudioCommentPublication(Fx.Account, Target, "Hi", clip.Descriptor, N(1), N(2), N(3));
        var client = new AudioCommentClient(fx.Backend, transport);
        var approval = AudioCommentPublicationApproval.Parse(ApprovalJson(p), p);
        fx.Http.Reply("POST", "/functions/v1/audio-comments?action=review", 200, new JsonObject { ["approval"] = approval.Record.DeepClone() }.ToJsonString());
        Assert.True((await client.ReviewAsync(p)).Permits(p));
        Assert.Equal("{\"intent\":" + Rec.Text(p.ToJson()) + "}", fx.Http.Requests.Last().Body);
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=publish", 200, new JsonObject { ["receipt"] = ReceiptJson(p) }.ToJsonString());
        var receipt = await client.PublishAsync(p, bytes, approval);
        Assert.Equal(p.CommentId, receipt.Publication.CommentId);
        var sent = Rec.ParseObject(fx.Http.Requests.Last().Body);
        Assert.Equal(new[] { "approval", "audio_base64", "intent" }, sent.Select(k => k.Key).Order().ToArray());
        Assert.Equal(Convert.ToBase64String(bytes), sent["audio_base64"]!.ToString());
        Assert.Equal(new[] { "audio_base64", "intent" }, Rec.ParseObject(Encoding.UTF8.GetString(AudioCommentClient.PublishBody(p, bytes, null))).Select(k => k.Key).Order().ToArray());
        Assert.Throws<AudioCommentException>(() => AudioCommentClient.PublishBody(p, new byte[bytes.Length], null));
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=publish", 200, new JsonObject { ["closed"] = new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "closed" } }.ToJsonString());
        await Assert.ThrowsAsync<AudioCommentPublicationClosed>(() => client.PublishAsync(p, bytes, approval));
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=publish", 429, "{}");
        var busy = await Assert.ThrowsAsync<BackendException>(() => client.PublishAsync(p, bytes, approval));
        Assert.Equal((AudioCommentClient.PublishBusy, BackendErrorKind.RateLimited), (busy.Message, busy.Kind));
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=publish", 502, "{}");
        var lost = await Assert.ThrowsAsync<BackendException>(() => client.PublishAsync(p, bytes, approval));
        Assert.Equal((AudioCommentClient.PublishUnconfirmed, BackendErrorKind.Unconfirmed), (lost.Message, lost.Kind));
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=publish", 200, new JsonObject { ["pending"] = new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "unconfirmed" } }.ToJsonString());
        await Assert.ThrowsAsync<AudioCommentException>(() => client.PublishAsync(p, bytes, approval));
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=resolve", 200, new JsonObject { ["pending"] = new JsonObject { ["protocol"] = 1, ["intent"] = p.ToJson(), ["state"] = "unconfirmed" } }.ToJsonString());
        Assert.IsType<AudioCommentPublicationStatus.Unconfirmed>(await client.ResolveAsync(p, close: true));
        Assert.Equal("{\"intent\":" + Rec.Text(p.ToJson()) + ",\"close\":true}", fx.Http.Requests.Last().Body);
        var remote = new AudioCommentRemote(ReceiptJson(p), Fx.Account, Target);
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=remove", 200, new JsonObject { ["protocol"] = 1, ["account"] = Fx.Account, ["operation_id"] = N(1), ["comment_id"] = N(2), ["state"] = "purged" }.ToJsonString());
        Assert.Equal(N(2), (await client.RemoveAsync(remote)).CommentId);
        fx.Http.Clear(); fx.Http.Reply("POST", "/functions/v1/audio-comments?action=remove", 500, "{}");
        Assert.Equal(AudioCommentClient.RemoveFailed, (await Assert.ThrowsAsync<BackendException>(() => client.RemoveAsync(remote))).Message);
        Assert.Equal("Removal couldn’t be confirmed. Refresh the conversation before trying again.", AudioCommentClient.RemoveFailed);
    }

    [Fact]
    public async Task ClientWithoutASessionSendsNothing()
    {
        await using var fx = new Fx(signedIn: false); using var transport = new CloudTransport(fx.Backend, fx.Http);
        var client = new AudioCommentClient(fx.Backend, transport);
        await Assert.ThrowsAsync<BackendException>(() => client.ListAsync(Own));
        Assert.Empty(fx.Http.Requests);
    }
}

static class AudioTestExtensions
{
    public static JsonObject Also(this JsonObject o, Action<JsonObject> change) { change(o); return o; }
}
