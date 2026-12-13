using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's WorkflowStarterTests (five tests), plus checks for the Windows document shape.</summary>
public class ProjectWorkflowStarterTests
{
    const string Owner = "ca000000-0000-4000-8000-000000000001";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static IEnumerable<string> Titles(ProjectTemplate t) => t.Tasks.Select(x => x.StrOr("title"));

    [Fact]
    public void EveryStarterCanBeSavedAndTransferredWithoutAnAccount()
    {
        Assert.Equal(4, WorkflowStarter.All.Select(s => s.Id).Distinct().Count());
        foreach (var starter in WorkflowStarter.All)
        {
            var file = starter.File();
            Assert.Equal(ProjectTemplateKind.Project, file.Template.Kind);
            Assert.False(file.Template.RequiresHeadingSupport);
            Assert.NotEmpty(file.Template.Tasks);
            var reopened = ProjectTemplateFile.Read(file.Encoded());
            Assert.Equal(starter.Name, reopened.Name);
            Assert.Equal(Titles(file.Template), Titles(reopened.Template));
            Assert.Equal(file.Template.Sections.Select(s => s.StrOr("name")), reopened.Template.Sections.Select(s => s.StrOr("name")));
            Assert.Equal(Titles(file.Template), Titles(ProjectTemplateFile.Read(file.EncodedCsv()).Template));
            foreach (var row in file.Template.Projects.Concat(file.Template.Sections).Concat(file.Template.Tasks))
            {
                Assert.False(row.ContainsKey("user_id"));
                Assert.False(row.ContainsKey("assigned_to"));
                Assert.False(row.ContainsKey("completed_at"));
            }
        }
    }

    [Fact]
    public void RunsGetFreshIdentitiesAndRetainSectionOrderAndNotes()
    {
        foreach (var starter in WorkflowStarter.All)
        {
            var template = starter.File().Template;
            var first = template.Instantiate(Owner, "My workflow", now: Now);
            var second = template.Instantiate(Owner, "Another workflow", now: Now);
            Assert.Empty(first.Select(c => c.RecordId).Intersect(second.Select(c => c.RecordId)));
            var tasks = first.Where(c => c.Table == "tasks").Select(c => c.Fields).ToList();
            Assert.Equal(Titles(template), tasks.Select(t => t.StrOr("title")));
            Assert.Equal(template.Tasks.Select(t => t.StrOr("description")), tasks.Select(t => t.StrOr("description")));
            var sections = first.Where(c => c.Table == "sections").ToList();
            Assert.Equal(template.Sections.Select(s => s.StrOr("name")), sections.Select(s => s.Fields.StrOr("name")));
            foreach (var section in sections)
            {
                var key = "group:" + section.Fields.StrOr("project_id") + ":" + section.RecordId;
                var order = Assert.Single(first, c => c.Table == "view_orders" && c.RecordId == key);
                Assert.Equal(tasks.Where(t => t.StrOr("section_id") == section.RecordId).Select(t => t.Id()), order.Fields.Strings("ids"));
            }
            Assert.All(first, c => { Assert.Equal(Owner, c.Fields.StrOr("user_id")); Assert.True(c.InsertOnly); });
        }
    }

    [Fact]
    public void StartersDoNotInventDatesRecurrenceOrReminders()
    {
        foreach (var starter in WorkflowStarter.All)
        {
            var run = starter.File().Template.Instantiate(Owner, starter.Name, start: new DateOnly(2026, 10, 1), now: Now);
            foreach (var change in run.Where(c => c.Table == "tasks"))
            {
                var task = change.Fields;
                Assert.True(task.IsNull("due_date") && task.StrOr("due_date") == "");
                Assert.True(task.IsNull("deadline_date"));
                Assert.False(task.Bool("is_recurring"));
                Assert.True(task.Arr("reminder_specs") is null || task.Arr("reminder_specs")!.Count == 0);
                Assert.False(task.Bool("completed"));
                Assert.InRange(task.Int("duration_minutes"), 1, 10080);
            }
        }
    }

    /// <summary>
    /// The Mac test exercises WorkflowUndo (the hosted undo bridge, which Windows does not have). This keeps the part that matters here: a run only
    /// adds rows, so removing exactly those rows restores the earlier work and the saved definition, and applying them again brings the run back.
    /// </summary>
    [Fact]
    public void RunLeavesExistingWorkAndTheSavedDefinitionUntouched()
    {
        foreach (var starter in WorkflowStarter.All)
        {
            var file = starter.File();
            var old = MultiLineCapture.NewTask(Owner, "", Now); old["id"] = "old-task"; old["title"] = "Already saved";
            var definition = new JsonObject { ["id"] = "definition", ["user_id"] = Owner, ["name"] = file.Name, ["document"] = file.Template.Document.DeepClone() };
            var snapshot = new Snapshot { Tables = new() { ["tasks"] = [old], [ProjectTemplate.Table] = [definition] } };
            var changes = file.Template.Instantiate(Owner, starter.Name, now: Now);
            foreach (var c in changes) snapshot.Apply(c);
            Assert.Equal(file.Template.Tasks.Count + 1, snapshot.Rows("tasks").Count);
            var created = changes.Select(c => (c.Table, c.RecordId)).ToHashSet();
            var after = snapshot.Clone();
            foreach (var (table, id) in created) after.Tables[table] = after.Rows(table).Where(r => r.Id() != id).ToList();
            Assert.Equal(old.ToJsonString(), Assert.Single(after.Rows("tasks")).ToJsonString());
            Assert.Equal(definition.ToJsonString(), Assert.Single(after.Rows(ProjectTemplate.Table)).ToJsonString());
            foreach (var c in changes) after.Apply(c);
            Assert.Equal(file.Template.Tasks.Count + 1, after.Rows("tasks").Count);
            Assert.Equal(definition.ToJsonString(), Assert.Single(after.Rows(ProjectTemplate.Table)).ToJsonString());
        }
    }

    [Fact]
    public void SearchFindsPurposeAndTrimsWhitespace()
    {
        Assert.Equal([WorkflowStarter.WeeklyReset], WorkflowStarter.Matching("  WEEKLY  "));
        Assert.Equal([WorkflowStarter.TripPreparation], WorkflowStarter.Matching("bookings"));
        Assert.Equal([WorkflowStarter.MeetingFollowUp], WorkflowStarter.Matching("discussion"));
        Assert.Equal(WorkflowStarter.All, WorkflowStarter.Matching(""));
        Assert.Empty(WorkflowStarter.Matching("no such workflow"));
    }

    [Fact]
    public void WordingAndShapeMatchTheMac()
    {
        Assert.Equal(["Weekly reset", "Project kickoff", "Meeting follow-up", "Trip preparation"], WorkflowStarter.All.Select(s => s.Name));
        Assert.Equal(["weeklyReset", "projectKickoff", "meetingFollowUp", "tripPreparation"], WorkflowStarter.All.Select(s => s.Id));
        Assert.Equal([6, 6, 5, 6], WorkflowStarter.All.Select(s => s.File().Template.Tasks.Count));
        var weekly = WorkflowStarter.WeeklyReset.Document();
        Assert.Equal("#8b5cf6", weekly.Arr("projects")![0]!.AsObject().StrOr("color"));
        Assert.Equal("starter-task-1-2", weekly.Arr("tasks")![5]!.AsObject().StrOr("id"));
        Assert.Equal(10, weekly.Arr("tasks")![5]!.AsObject().Int("duration_minutes"));
        Assert.Equal(4, weekly.Arr("tasks")![0]!.AsObject().Int("priority"));
    }
}
