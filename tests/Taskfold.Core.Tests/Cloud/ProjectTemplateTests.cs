using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class ProjectTemplateTests
{
    const string Owner = "11111111-1111-4111-8111-111111111111";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static JsonObject J(string s) => Rec.ParseObject(s);

    static JsonObject Project(string id, string parent = "", bool archived = false)
        => new() { ["id"] = id, ["user_id"] = Owner, ["name"] = id, ["parent_id"] = parent.Length == 0 ? null : parent, ["is_archived"] = archived };

    static Snapshot Fixture()
    {
        var section = J("""{"id":"section","name":"Prepare","project_id":"root","order_index":0}""");
        var label = J("""{"id":"label","name":"Studio","color":"#123456"}""");
        var task = MultiLineCapture.NewTask(Owner, "root", Now);
        task["id"] = "source"; task["title"] = "Design review"; task["section_id"] = "section"; task["due_date"] = "2026-10-20"; task["deadline_date"] = "2026-10-23";
        task["labels"] = new JsonArray("label"); task["completed"] = true; task["comments"] = new JsonArray(new JsonObject { ["text"] = "Private discussion" });
        var sub = MultiLineCapture.NewTask(Owner, "", Now); sub["title"] = "Prepare outline"; sub["completed"] = true;
        task["subtasks"] = new JsonArray(sub);
        var second = MultiLineCapture.NewTask(Owner, "child", Now); second["id"] = "second"; second["title"] = "Follow up"; second["due_date"] = "2026-10-22";
        return new Snapshot { Tables = new() { ["projects"] = [Project("root"), Project("child", "root")], ["sections"] = [section], ["tasks"] = [task, second], ["labels"] = [label] } };
    }

    // ---- ported: project hierarchy

    [Fact]
    public void ParentArchiveHidesDescendantsAndRestoreKeepsExplicitChildArchive()
    {
        var rows = new List<JsonObject> { Project("root"), Project("child", "root"), Project("kept", "root", true) };
        rows[0]["is_archived"] = true;
        Assert.Equal(new[] { "child", "kept", "root" }, ProjectHierarchy.Outline(rows, true).Select(i => i.Id).OrderBy(x => x));
        rows[0]["is_archived"] = false;
        Assert.Equal(new[] { "root", "child" }, ProjectHierarchy.Outline(rows).Select(i => i.Id));
        Assert.Contains("kept", ProjectOrganization.ArchivedIds(rows));
    }

    [Fact]
    public void CyclesAndDescendantMovesAreRejectedWithoutHangingTheOutline()
    {
        var rows = new List<JsonObject> { Project("a"), Project("b", "a"), Project("c", "b") };
        var moved = rows[0].Clone(); moved["parent_id"] = "c";
        Assert.Throws<FeatureFailure>(() => ProjectHierarchy.Validate(moved, rows[0], Owner, rows));
        rows[0] = moved;
        Assert.Equal(3, ProjectHierarchy.Outline(rows, true).Count);
        Assert.Empty(ProjectHierarchy.ParentChoices(rows[0], Owner, rows));
    }

    [Fact]
    public void MovingASubtreeAccountsForItsFullDepth()
    {
        var rows = Enumerable.Range(0, 19).Select(i => Project("p" + i, i == 0 ? "" : "p" + (i - 1))).ToList();
        var root = Project("sub"); var child = Project("leaf", "sub"); rows.Add(root); rows.Add(child);
        var moved = root.Clone(); moved["parent_id"] = "p18";
        Assert.Throws<FeatureFailure>(() => ProjectHierarchy.Validate(moved, root, Owner, rows));
        moved["parent_id"] = "p17";
        ProjectHierarchy.Validate(moved, root, Owner, rows);
    }

    [Fact]
    public void ForeignParentsAndMemberOrganizationChangesAreRejected()
    {
        var foreign = Project("foreign"); foreign["user_id"] = "other";
        Assert.Throws<FeatureFailure>(() => ProjectHierarchy.Validate(Project("mine", "foreign"), null, Owner, [foreign]));
        var archived = foreign.Clone(); archived["is_archived"] = true;
        Assert.Throws<FeatureFailure>(() => ProjectHierarchy.Validate(archived, foreign, Owner, [foreign]));
        var renamed = foreign.Clone(); renamed["name"] = "Shared rename";
        ProjectHierarchy.Validate(renamed, foreign, Owner, [foreign]);
    }

    [Fact]
    public void OutlineKeepsTheTreeAndStableSiblingOrder()
    {
        var a = Project("a"); var b = Project("b"); var child = Project("child", "b");
        a["order_index"] = 2; b["order_index"] = 1; child["order_index"] = 0;
        var rows = ProjectHierarchy.Outline([child, a, b]);
        Assert.Equal(new[] { "b", "child", "a" }, rows.Select(r => r.Id));
        Assert.Equal(new[] { 0, 1, 0 }, rows.Select(r => r.Depth));
    }

    [Fact]
    public void ArchiveAndMoveWritesCarryTheirBaseline()
    {
        var rows = new List<JsonObject> { Project("a"), Project("b") };
        var archive = ProjectHierarchy.SetArchived(rows[0], true, Owner, rows)!;
        Assert.Equal("PATCH", archive.Method);
        Assert.Equal("""{"is_archived":true}""", archive.Fields.ToJsonString());
        Assert.Equal("""{"is_archived":false}""", archive.Baseline!.ToJsonString());
        Assert.Null(ProjectHierarchy.SetArchived(rows[0], false, Owner, rows));
        var move = ProjectHierarchy.SetParent(rows[1], "a", Owner, rows)!;
        Assert.Equal("""{"parent_id":"a"}""", move.Fields.ToJsonString());
        Assert.Throws<FeatureFailure>(() => ProjectHierarchy.SetArchived(Project("x") is var p && p.Remove("user_id") ? p : p, true, Owner, rows));
    }

    // ---- ported: capture and use

    [Fact]
    public void ProjectTemplatePreservesStructureAndOffsetsButNeverHistoryOrOwnership()
    {
        var source = Fixture();
        var template = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", source, Now);
        var run = "22222222-2222-4222-8222-222222222222";
        var changes = template.Instantiate("recipient", "October launch", start: new DateOnly(2026, 11, 1), run: run, now: Now);
        Assert.Equal(2, changes.Count(c => c.Table == "projects"));
        Assert.Single(changes, c => c.Table == "sections");
        var tasks = changes.Where(c => c.Table == "tasks").Select(c => c.Fields).ToList();
        var first = tasks.Single(t => t.StrOr("title") == "Design review");
        Assert.Equal("2026-11-01", first.Str("due_date"));
        Assert.Equal("2026-11-04", first.Str("deadline_date"));
        Assert.False(first.Bool("completed"));
        Assert.Empty(first.Arr("comments")!);
        Assert.False(first.ContainsKey("subtasks"));
        var child = tasks.Single(t => t.StrOr("parent_id") == first.Id());
        Assert.False(child.Bool("completed"));
        Assert.True(changes.All(c => c.Fields.Str("user_id") == "recipient"));
        Assert.NotEqual("source", first.Id());
        Assert.NotEqual("", first.StrOr("task_generation"));
        Assert.True(changes.All(c => c.InsertOnly && c.Method == "POST"));
        var retry = template.Instantiate("recipient", "October launch", start: new DateOnly(2026, 11, 1), run: run, now: Now);
        Assert.Equal(changes.Select(c => c.RecordId), retry.Select(c => c.RecordId));
        var next = template.Instantiate("recipient", "Next run", now: Now);
        Assert.Empty(changes.Select(c => c.RecordId).Intersect(next.Select(c => c.RecordId)));
        Assert.True(source.Rows("tasks")[0].Bool("completed"));
    }

    [Fact]
    public void ProjectRootTakesTheChosenNameAndNewListOrderRows()
    {
        var template = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now);
        var changes = template.Instantiate(Owner, "  October launch  ", now: Now);
        var rootRow = changes.First(c => c.Table == "projects" && c.Fields.IsNull("parent_id"));
        Assert.Equal("October launch", rootRow.Fields.Str("name"));
        Assert.False(rootRow.Fields.Bool("is_archived"));
        var orders = changes.Where(c => c.Table == "view_orders").ToList();
        Assert.NotEmpty(orders);
        Assert.All(orders, o => Assert.StartsWith("group:", o.RecordId));
    }

    [Fact]
    public void TemplateUseWithoutADateClearsTheScheduleAndReusesAnExistingLabel()
    {
        var source = Fixture();
        var template = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", source, Now);
        var changes = template.Instantiate(Owner, "", labels: source.Rows("labels"), now: Now);
        Assert.DoesNotContain(changes, c => c.Table is "labels" or "projects" or "sections");
        var task = changes.First(c => c.Table == "tasks").Fields;
        Assert.True(task.IsNull("due_date") && task.IsNull("deadline_date"));
        Assert.Equal("""["label"]""", task["labels"]!.ToJsonString());
        Assert.DoesNotContain(changes, c => c.Table == "view_orders");
    }

    [Fact]
    public void ANewLabelIsCreatedOnceWithItsColor()
    {
        var template = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", Fixture(), Now);
        var changes = template.Instantiate(Owner, "", now: Now);
        var label = Assert.Single(changes, c => c.Table == "labels").Fields;
        Assert.Equal("Studio", label.Str("name"));
        Assert.Equal("#123456", label.Str("color"));
    }

    [Fact]
    public void SectionTemplateRequiresADestinationAndCreatesItsOwnSection()
    {
        var template = ProjectTemplate.Capture(ProjectTemplateKind.Section, "section", Fixture(), Now);
        Assert.Throws<FeatureFailure>(() => template.Instantiate(Owner, ""));
        var changes = template.Instantiate(Owner, "", "destination", now: Now);
        Assert.Equal("destination", changes.First(c => c.Table == "sections").Fields.Str("project_id"));
        Assert.Equal("destination", changes.First(c => c.Table == "tasks").Fields.Str("project_id"));
    }

    [Fact]
    public void UnknownVersionAndBrokenReferencesFailClosed()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var v2 = doc.Clone(); v2["version"] = 2;
        Assert.Throws<FeatureFailure>(() => new ProjectTemplate(v2));
        var noSections = doc.Clone(); noSections["sections"] = new JsonArray();
        Assert.Throws<FeatureFailure>(() => new ProjectTemplate(noSections));
        var noProjects = doc.Clone(); noProjects["projects"] = new JsonArray();
        Assert.Throws<FeatureFailure>(() => new ProjectTemplate(noProjects));
    }

    [Fact]
    public void CaptureTurnsDatesIntoOffsetsFromTheEarliestPlannedDay()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var tasks = doc.Arr("tasks")!.OfType<JsonObject>().ToList();
        var first = tasks.Single(t => t.StrOr("title") == "Design review");
        Assert.Equal(0, (int)first["planned_offset"]!);
        Assert.Equal(3, (int)first["deadline_offset"]!);
        Assert.Equal(2, (int)tasks.Single(t => t.StrOr("title") == "Follow up")["planned_offset"]!);
        Assert.Equal("""[{"name":"Studio","color":"#123456"}]""", first["labels"]!.ToJsonString());
        Assert.False(first.ContainsKey("completed"));
    }

    [Fact]
    public void CaptureNestsChildRowsUnderTheirParent()
    {
        var snap = Fixture();
        var parent = snap.Rows("tasks")[0]; parent.Remove("subtasks");
        var kid = MultiLineCapture.NewTask(Owner, "root", Now); kid["id"] = "kid"; kid["title"] = "Child"; kid["parent_id"] = "source"; kid["child_order"] = 1;
        snap.Rows("tasks").Add(kid);
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", snap, Now).Document;
        var tasks = doc.Arr("tasks")!.OfType<JsonObject>().ToList();
        Assert.DoesNotContain(tasks, t => t.StrOr("title") == "Child");
        Assert.Equal("Child", tasks.Single(t => t.StrOr("title") == "Design review").Arr("subtasks")!.OfType<JsonObject>().Single().StrOr("title"));
    }

    // ---- ported: editing

    [Fact]
    public void DefinitionEditsKeepNestedIdentities()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var items = ProjectTemplateEditing.Tasks(doc);
        var parent = items.First(i => i.Record.StrOr("title") == "Design review");
        var sub = items.First(i => i.Depth == 1);
        var edited = ProjectTemplateEditing.EditingTask(doc, sub, J("""{"title":"Outline v2","priority":2}"""), false);
        var after = ProjectTemplateEditing.Tasks(edited);
        Assert.Equal("Outline v2", after.First(i => i.Depth == 1).Record.StrOr("title"));
        Assert.Equal(parent.Record.Str("id"), after.First(i => i.Depth == 0 && i.Record.StrOr("title") == "Design review").Record.Str("id"));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateEditing.EditingTask(edited, sub, J("""{"title":"Stale"}"""), false));
    }

    [Fact]
    public void ChildAddMoveAndOrganizationRenameAreDraftOnly()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var original = doc.ToJsonString();
        var parent = ProjectTemplateEditing.Tasks(doc).First(i => i.Record.StrOr("title") == "Design review");
        var added = ProjectTemplateEditing.Adding(doc, parent, "33333333-3333-4333-8333-333333333333");
        Assert.Equal(2, ProjectTemplateEditing.Tasks(added).Count(i => i.Depth == 1));
        var firstChild = ProjectTemplateEditing.Tasks(added).First(i => i.Depth == 1);
        var moved = ProjectTemplateEditing.Moving(added, firstChild, 1);
        Assert.Equal("New task", ProjectTemplateEditing.Tasks(moved).First(i => i.Depth == 1).Record.StrOr("title"));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateEditing.Moving(moved, ProjectTemplateEditing.Tasks(moved).Last(i => i.Depth == 1), 1));
        var removed = ProjectTemplateEditing.Changing(added, ProjectTemplateEditing.Tasks(added).Last(i => i.Depth == 1), new JsonObject(), true);
        Assert.Equal(1, ProjectTemplateEditing.Tasks(removed).Count(i => i.Depth == 1));
        var renamed = ProjectTemplateEditing.Renamed(doc, "sections", "section", "  Plan  ");
        Assert.Equal("Plan", renamed.Arr("sections")!.OfType<JsonObject>().Single().StrOr("name"));
        Assert.Equal(original, doc.ToJsonString());
        Assert.Throws<FeatureFailure>(() => ProjectTemplateEditing.Renamed(doc, "tasks", "x", "y"));
        var taskDoc = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", Fixture(), Now).Document;
        Assert.Throws<FeatureFailure>(() => ProjectTemplateEditing.Adding(taskDoc));
    }

    [Fact]
    public void HeadingTypePromotesTheDocumentOnlyWhenEnabled()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", Fixture(), Now).Document;
        var item = ProjectTemplateEditing.Tasks(doc)[0];
        Assert.Throws<FeatureFailure>(() => ProjectTemplateEditing.EditingTask(doc, item, J("""{"is_heading":true}"""), false));
        var promoted = ProjectTemplateEditing.EditingTask(doc, item, J("""{"is_heading":true}"""), true);
        Assert.Equal(2, (int)promoted["version"]!);
        Assert.Equal("""["task_headings"]""", promoted["capabilities"]!.ToJsonString());
        Assert.Contains("1 heading", ProjectTemplateEditing.Summary(promoted));
    }

    [Fact]
    public void SaveEditDeleteAndDuplicateUseTheTemplateRowShape()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", Fixture(), Now).Document;
        var save = ProjectTemplateRows.Save(Owner, "  Weekly review ", doc, "44444444-4444-4444-8444-444444444444");
        Assert.Equal("project_templates", save.Table);
        Assert.True(save.InsertOnly);
        Assert.Equal("Weekly review", save.Fields.Str("name"));
        Assert.Equal(new[] { "document", "id", "name", "user_id" }, save.Fields.Select(p => p.Key).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateRows.Save(Owner, "  ", doc));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateRows.Save(Owner, new string('x', 161), doc));
        var row = save.Fields.Clone();
        var edited = ProjectTemplateRows.Edit(row, "Renamed", doc, row.Clone());
        var patch = ProjectTemplateRows.Patch(row, edited)!;
        Assert.Equal("""{"name":"Renamed"}""", patch.Fields.ToJsonString());
        Assert.Equal(row.ToJsonString(), patch.Baseline!.ToJsonString());
        Assert.Throws<FeatureFailure>(() => ProjectTemplateRows.Edit(row, "Renamed", doc, null));
        var changed = row.Clone(); changed["name"] = "Elsewhere";
        Assert.Throws<FeatureFailure>(() => ProjectTemplateRows.Edit(row, "Renamed", doc, changed));
        var del = ProjectTemplateRows.Delete(row);
        Assert.Equal("DELETE", del.Method);
        Assert.NotNull(del.Baseline!["document"]);
        Assert.Equal("Weekly review copy", ProjectTemplateRows.Duplicate(row, Owner).Fields.Str("name"));
    }

    // ---- files and CSV

    [Fact]
    public void FileRoundTripReplacesSourceIdsWithFileLocalReferences()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var file = new ProjectTemplateFile("Launch", doc);
        var bytes = file.Encoded();
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"project-0001\"", text);
        Assert.DoesNotContain("\"id\": \"root\"", text);
        var read = ProjectTemplateFile.Read(bytes);
        Assert.Equal("Launch", read.Name);
        Assert.Equal(2, read.Template.Projects.Count);
        Assert.Equal("task-1", read.Template.Tasks[0].StrOr("id").Length > 0 ? read.Template.Tasks[0].Str("id") : "");
        Assert.Throws<FeatureFailure>(() => ProjectTemplateFile.Read(Encoding.UTF8.GetBytes("""{"format":"workspace-backup"}""")));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateFile.Read(Encoding.UTF8.GetBytes("nope")));
    }

    [Fact]
    public void CsvRoundTripKeepsStructureAndProtectsFormulas()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var tasks = (JsonArray)doc["tasks"]!;
        tasks.OfType<JsonObject>().Single(t => t.StrOr("title") == "Design review")["title"] = "=SUM(A1)";
        var file = new ProjectTemplateFile("Launch", doc);
        var csv = file.EncodedCsv();
        var text = Encoding.UTF8.GetString(csv);
        Assert.StartsWith("\"format\",\"document_version\",\"workflow\"", text);
        Assert.Contains("\"'=SUM(A1)\"", text);
        Assert.EndsWith("\r\n", text);
        var read = ProjectTemplateFile.Read(csv);
        Assert.Equal("=SUM(A1)", read.Template.Tasks.First(t => t.StrOr("title").StartsWith('=')).StrOr("title"));
        Assert.Equal(2, read.Template.Tasks.Count);
        Assert.Single(read.Template.Tasks.Single(t => t.StrOr("title").StartsWith('=')).Arr("subtasks")!);
        Assert.Equal("Launch", read.Name);
    }

    [Fact]
    public void CsvParsingIsStrict()
    {
        Assert.Equal([["a", "b\nc", "d\"e"]], ProjectTemplateCsv.Rows(Encoding.UTF8.GetBytes("a,\"b\nc\",\"d\"\"e\"\n")));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateCsv.Rows(Encoding.UTF8.GetBytes("\"open")));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateCsv.Rows(Encoding.UTF8.GetBytes("a\"b")));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateCsv.Rows([0xff, 0xfe, 0x41]));
        Assert.Throws<FeatureFailure>(() => ProjectTemplateCsv.Decode(Encoding.UTF8.GetBytes("format,document_version,x\r\n1,2,3\r\n")));
    }

    [Fact]
    public void DocumentLimitsAndFieldChecks()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", Fixture(), Now).Document;
        foreach (var (k, v) in new (string, JsonNode?)[] { ("priority", 9), ("duration_minutes", 0), ("planned_offset", 400000), ("due_time", "25:00"), ("time_zone", "Mars/Olympus"), ("title", "   "), ("labels", new JsonArray(new JsonObject { ["name"] = "" })) })
        {
            var bad = doc.Clone();
            ((JsonObject)((JsonArray)bad["tasks"]!)[0]!)[k] = v;
            Assert.Throws<FeatureFailure>(() => new ProjectTemplate(bad));
        }
        var good = doc.Clone();
        ((JsonObject)((JsonArray)good["tasks"]!)[0]!)["due_time"] = "09:30";
        ((JsonObject)((JsonArray)good["tasks"]!)[0]!)["time_zone"] = "UTC";
        _ = new ProjectTemplate(good);
        var hooks = new ProjectTemplateHooks(RecurrenceValid: _ => false);
        var repeating = doc.Clone();
        ((JsonObject)((JsonArray)repeating["tasks"]!)[0]!)["is_recurring"] = true;
        Assert.Throws<FeatureFailure>(() => new ProjectTemplate(repeating, hooks));
        _ = new ProjectTemplate(repeating);
    }

    [Fact]
    public void ReviewTextListsProjectsSectionsAndTasks()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        var text = ProjectTemplateEditing.ReviewText(doc);
        Assert.Contains("2 projects · 1 section · 3 tasks and subtasks", text);
        Assert.Contains("Project: child · inside root", text);
        Assert.Contains("Section: Prepare · root", text);
        Assert.Contains("Subtask level 1: Prepare outline", text);
        Assert.Contains("Studio", text);
        Assert.Equal("Unsupported template definition", ProjectTemplateEditing.Summary(new JsonObject()));
    }
}
