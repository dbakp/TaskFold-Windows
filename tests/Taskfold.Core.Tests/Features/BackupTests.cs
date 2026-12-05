using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the pure parts of BackupTests / BackupV3Tests / BackupFileReadTests.</summary>
public class BackupTests
{
    const string Me = "11111111-1111-4111-8111-111111111111";
    const string Other = "22222222-2222-4222-8222-222222222222";
    const string P1 = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const string T1 = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const string T2 = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    static readonly DateTimeOffset Now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    static Snapshot Work(string user = Me)
    {
        var s = new Snapshot();
        s.Rows("projects").Add(R.O(("id", P1), ("user_id", user), ("name", "Home"), ("color", "#fff")));
        s.Rows("tasks").Add(R.O(("id", T1), ("user_id", user), ("title", "Buy milk"), ("completed", false), ("project_id", P1), ("priority", 2)));
        return s;
    }

    [Fact]
    public void RoundTripsThroughBytes()
    {
        var backup = WorkspaceBackup.Make(Work(), Me, Now);
        Assert.Equal(1, backup.Version);
        var read = WorkspaceBackup.Read(backup.Data());
        Assert.Equal(backup.Id, read.Id);
        Assert.Single(read.Tables["tasks"]);
    }

    [Fact]
    public void DataIsSwiftPrettySortedJson()
    {
        var text = System.Text.Encoding.UTF8.GetString(WorkspaceBackup.Make(Work(), Me, Now).Data());
        Assert.StartsWith("{\n  \"createdAt\" : ", text);
        Assert.Contains("\"format\" : \"com.taskfold.workspace\"", text);
    }

    [Fact]
    public void HeadingsSelectVersionTwoWithCapability()
    {
        var s = Work(); s.Rows("tasks")[0]["is_heading"] = false;
        var b = WorkspaceBackup.Make(s, Me, Now);
        Assert.Equal(2, b.Version);
        Assert.Equal(["task_headings"], b.Capabilities);
    }

    [Fact]
    public void ChildRowsSelectVersionThree()
    {
        var s = Work(); s.Rows("tasks").Add(R.O(("id", T2), ("user_id", Me), ("title", "Sub"), ("completed", false), ("project_id", P1), ("parent_id", T1)));
        Assert.Equal(3, WorkspaceBackup.Make(s, Me, Now).Version);
    }

    [Fact]
    public void DependencyRowsAreNotExported()
    {
        var s = Work(); s.Rows("task_dependencies").Add(R.O(("id", "x"), ("task_id", T1)));
        Assert.False(WorkspaceBackup.Make(s, Me, Now).Tables.ContainsKey("task_dependencies"));
    }

    [Fact]
    public void UnknownFormatAndVersionAreRefused()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("""{"format":"other","version":1,"tables":{}}""");
        Assert.Throws<BackupFailure>(() => WorkspaceBackup.Read(bytes));
        var future = System.Text.Encoding.UTF8.GetBytes("""{"format":"com.taskfold.workspace","version":9,"tables":{}}""");
        Assert.Throws<BackupFailure>(() => WorkspaceBackup.Read(future));
    }

    [Fact]
    public void UnknownColumnFailsClosed()
    {
        var b = WorkspaceBackup.Make(Work(), Me, Now); b.Tables["tasks"][0]["surprise"] = 1;
        Assert.Throws<BackupFailure>(() => WorkspaceBackup.Read(b.Data()));
    }

    [Fact]
    public void LegacyDictionaryIsReadWithStableId()
    {
        var json = $$"""{"projects":[{"id":"{{P1}}","user_id":"{{Me}}","name":"Home"}],"tasks":[]}""";
        var a = WorkspaceBackup.Read(System.Text.Encoding.UTF8.GetBytes(json));
        var b = WorkspaceBackup.Read(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.True(a.Legacy); Assert.Equal(a.Id, b.Id);
    }

    [Fact]
    public void StableIdIsDeterministicVersion8Uuid()
    {
        var id = WorkspaceBackup.StableId("tasks", "x");
        Assert.Equal(id, WorkspaceBackup.StableId("tasks", "x"));
        Assert.NotEqual(id, WorkspaceBackup.StableId("tasks", "y"));
        Assert.True(FeatureSupport.IsUuid(id)); Assert.Equal('8', id[14]);
    }

    [Fact]
    public void RestoreIntoEmptyWorkspaceAddsParentsFirst()
    {
        var backup = WorkspaceBackup.Read(WorkspaceBackup.Make(Work(), Me, Now).Data());
        var plan = backup.Plan(new Snapshot(), Me);
        Assert.Equal(2, plan.Added);
        Assert.Equal("projects", plan.Changes[0].Table);
        Assert.Equal(P1, plan.Changes[0].RecordId);
        Assert.Equal(P1, plan.Changes[1].Fields.Str("project_id"));
    }

    [Fact]
    public void RestoreIntoOtherAccountRemapsIdsConsistently()
    {
        var backup = WorkspaceBackup.Read(WorkspaceBackup.Make(Work(), Me, Now).Data());
        var plan = backup.Plan(new Snapshot(), Other);
        var project = plan.Changes.First(c => c.Table == "projects"); var task = plan.Changes.First(c => c.Table == "tasks");
        Assert.NotEqual(P1, project.RecordId);
        Assert.Equal(project.RecordId, task.Fields.Str("project_id"));
        Assert.Equal(Other, task.Fields.Str("user_id"));
        var again = backup.Plan(new Snapshot(), Other);
        Assert.Equal(project.RecordId, again.Changes.First(c => c.Table == "projects").RecordId);
    }

    [Fact]
    public void KeepCurrentLeavesExistingRowsAlone()
    {
        var current = Work(); current.Rows("tasks")[0]["title"] = "Edited";
        var backup = WorkspaceBackup.Read(WorkspaceBackup.Make(Work(), Me, Now).Data());
        var plan = backup.Plan(current, Me, RestorePolicy.KeepCurrent);
        Assert.Equal(0, plan.Total); Assert.Equal(2, plan.Kept);
    }

    [Fact]
    public void BackupValuesPatchesWithBaseline()
    {
        var current = Work(); current.Rows("tasks")[0]["title"] = "Edited";
        var backup = WorkspaceBackup.Read(WorkspaceBackup.Make(Work(), Me, Now).Data());
        var plan = backup.Plan(current, Me, RestorePolicy.BackupValues);
        var patch = Assert.Single(plan.Changes, c => c.Table == "tasks");
        Assert.Equal(Mutation.Patch, patch.Method);
        Assert.Equal("Buy milk", patch.Fields.Str("title"));
        Assert.Equal("Edited", patch.Baseline!.Str("title"));
    }

    [Fact]
    public void PolicyTitles()
    {
        Assert.Equal("Keep current edits", RestorePolicy.KeepCurrent.Title());
        Assert.Equal("Use backup values", RestorePolicy.BackupValues.Title());
    }

    [Fact]
    public void ViewOrderKeysAndIdsAreRemapped()
    {
        var s = Work();
        s.Rows("view_orders").Add(R.O(("id", "scope:project:" + P1), ("user_id", Me), ("ids", R.A(T1))));
        var plan = WorkspaceBackup.Read(WorkspaceBackup.Make(s, Me, Now).Data()).Plan(new Snapshot(), Other);
        var order = plan.Changes.First(c => c.Table == "view_orders");
        var project = plan.Changes.First(c => c.Table == "projects").RecordId;
        Assert.Equal("scope:project:" + project, order.RecordId);
        Assert.Equal(plan.Changes.First(c => c.Table == "tasks").RecordId, order.Fields.Arr("ids")![0]!.GetValue<string>());
    }

    [Fact]
    public void RunningFocusSessionIsFrozenAsCheckpoint()
    {
        var s = Work();
        var session = FocusSession.Start(T1, 25, Now);
        s.Rows("focus_sessions").Add(FocusSessionChange.Make(session, null, Me).Fields);
        var backup = WorkspaceBackup.Make(s, Me, Now.AddMinutes(5));
        var state = backup.Tables["focus_sessions"][0]["state"]!;
        Assert.Equal("paused", FocusSession.FromDocument(state)!.Status.ToString().ToLowerInvariant());
    }

    [Fact]
    public void AssignmentToStrangerIsClearedWithWarning()
    {
        var s = Work(); s.Rows("tasks")[0]["assigned_to"] = Other;
        var plan = WorkspaceBackup.Read(WorkspaceBackup.Make(s, Me, Now).Data()).Plan(new Snapshot(), Me);
        Assert.Null(plan.Changes.First(c => c.Table == "tasks").Fields["assigned_to"]);
        Assert.Contains(plan.Warnings, w => w.Contains("assignments"));
    }

    [Fact]
    public void ChildRowsRestoreAfterTheirParent()
    {
        var s = Work(); s.Rows("tasks").Insert(0, R.O(("id", T2), ("user_id", Me), ("title", "Sub"), ("completed", false), ("project_id", P1), ("parent_id", T1)));
        var plan = WorkspaceBackup.Read(WorkspaceBackup.Make(s, Me, Now).Data()).Plan(new Snapshot(), Me, childRows: true);
        var order = plan.Changes.Where(c => c.Table == "tasks").Select(c => c.RecordId).ToList();
        Assert.True(order.IndexOf(T1) < order.IndexOf(T2));
    }

    [Fact]
    public void SubtaskCycleIsRefused()
    {
        var s = Work();
        s.Rows("tasks")[0]["parent_id"] = T2;
        s.Rows("tasks").Add(R.O(("id", T2), ("user_id", Me), ("title", "B"), ("completed", false), ("project_id", P1), ("parent_id", T1)));
        Assert.Throws<BackupFailure>(() => WorkspaceBackup.Read(WorkspaceBackup.Make(s, Me, Now).Data()));
    }

    [Fact]
    public void RecoveryCryptoRoundTripsAndRejectsWrongKey()
    {
        var key = RecoveryCrypto.NewKey(); var data = System.Text.Encoding.UTF8.GetBytes("hello");
        var sealedData = RecoveryCrypto.Seal(data, key);
        Assert.Equal(12 + 5 + 16, sealedData.Length);
        Assert.Equal(data, RecoveryCrypto.Open(sealedData, key));
        Assert.Throws<BackupFailure>(() => RecoveryCrypto.Open(sealedData, RecoveryCrypto.NewKey()));
    }
}
