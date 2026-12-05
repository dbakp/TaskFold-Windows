using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class ImportWriterTests
{
    const string Account = "11111111-1111-4111-8111-111111111111";
    static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    static ImportSourceKey K(ImportItemKind kind, string id) => new(ImportSource.TickTick, kind, id);

    static ImportPlan Plan()
    {
        var b = new ImportPlanBuilder(ImportSource.TickTick);
        b.Add(new ImportProject(K(ImportItemKind.Project, "p1"), "Launch", new ImportMapping("List", "Project")));
        b.Add(new ImportSection(K(ImportItemKind.Section, "s1"), K(ImportItemKind.Project, "p1"), "Doing", new ImportMapping("Column", "Section")));
        var tag = b.Label("blog", null);
        b.Add(new ImportTask(K(ImportItemKind.Task, "t1"), "Write the post") { ProjectKey = K(ImportItemKind.Project, "p1"), SectionKey = K(ImportItemKind.Section, "s1"), Priority = 1, Labels = [tag!], DueDate = "2026-12-04", Reminders = [new ImportReminder(BeforeMinutes: 30)], Notes = "Draft" });
        b.Add(new ImportTask(K(ImportItemKind.Task, "t2"), "Review") { ParentKey = K(ImportItemKind.Task, "t1"), Completed = true, CompletedAt = "2026-12-01" });
        return b.Plan;
    }

    static ImportWriter.Existing Empty => new([], [], [], [], []);

    [Fact]
    public void WritesProjectsSectionsLabelsAndTasksParentsFirst()
    {
        var w = ImportWriter.Write(Plan(), Account, Empty, "2026-12-05", Now);
        Assert.Equal(1, w.TasksAdded); Assert.Equal(1, w.SubtasksAdded); Assert.Equal(1, w.ProjectsAdded);
        Assert.All(w.Mutations, m => { Assert.True(m.InsertOnly); Assert.Equal(Mutation.Post, m.Method); });
        Assert.Equal(["labels", "projects", "sections", "tasks", "tasks"], w.Mutations.Select(m => m.Table));
        var project = w.Mutations.First(m => m.Table == "projects").Fields;
        var parent = w.Mutations.First(m => m.Table == "tasks").Fields;
        var child = w.Mutations.Last().Fields;
        Assert.Equal(project.Id(), parent["project_id"]!.GetValue<string>());
        Assert.Equal(parent.Id(), child["parent_id"]!.GetValue<string>());
        Assert.Equal(project.Id(), child["project_id"]!.GetValue<string>());
        Assert.Equal(1, child["child_order"]!.GetValue<int>());
        Assert.True(child["completed"]!.GetValue<bool>());
        Assert.Equal("Draft", parent["description"]!.GetValue<string>());
        Assert.Equal(1, parent["priority"]!.GetValue<int>());
        Assert.Single(parent["reminder_specs"]!.AsArray());
        Assert.Equal("ticktick", parent["source_metadata"]!["provider"]!.GetValue<string>());
        Assert.Equal(Account, project["user_id"]!.GetValue<string>());
    }

    [Fact]
    public void ASecondRunSkipsWhatIsAlreadyThere()
    {
        var first = ImportWriter.Write(Plan(), Account, Empty, "2026-12-05", Now);
        var s = new Snapshot();
        foreach (var m in first.Mutations) s.Rows(m.Table).Add(m.Fields);
        var again = ImportWriter.Write(Plan(), Account, ImportWriter.Existing.Of(s), "2026-12-05", Now);
        Assert.Empty(again.Mutations);
        Assert.Equal(0, again.TasksAdded + again.SubtasksAdded + again.ProjectsAdded);
    }

    [Fact]
    public void ReusesAnExistingLabelByName()
    {
        var labels = new List<JsonObject> { new() { ["id"] = "22222222-2222-4222-8222-222222222222", ["name"] = "Blog" } };
        var w = ImportWriter.Write(Plan(), Account, new([], [], labels, [], []), "2026-12-05", Now);
        Assert.DoesNotContain(w.Mutations, m => m.Table == "labels");
        Assert.Equal("22222222-2222-4222-8222-222222222222", w.Mutations.First(m => m.Table == "tasks").Fields["labels"]![0]!.GetValue<string>());
    }
}
