using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>The Focus chooser's search: every word must match title, project, section or notes; completed tasks and headings never appear.</summary>
public class FocusTaskCatalogTests
{
    static JsonObject Task(string id, string title, string? project = null, string? section = null, string? notes = null, bool done = false, bool heading = false)
        => new() { ["id"] = id, ["title"] = title, ["project_id"] = project, ["section_id"] = section, ["description"] = notes, ["completed"] = done, ["is_heading"] = heading };

    static readonly JsonObject[] Projects = [new() { ["id"] = "p1", ["name"] = "Café relaunch" }];
    static readonly JsonObject[] Sections = [new() { ["id"] = "s1", ["name"] = "Design" }];

    [Fact]
    public void ListsOpenTasksByTitleWithTheirContext()
    {
        var tasks = new[] { Task("b", "Write copy", "p1", "s1"), Task("a", "Call Anna"), Task("c", "Done thing", done: true), Task("d", "A heading", heading: true) };
        var all = FocusTaskCatalog.Choices(tasks, Projects, Sections);
        Assert.Equal(["a", "b"], all.Select(c => c.Id));
        Assert.Equal("Café relaunch / Design", all[1].Context);
    }

    [Fact]
    public void EveryWordMustMatchAcrossTitleProjectSectionAndNotesIgnoringCaseAndAccents()
    {
        var tasks = new[] { Task("a", "Write copy", "p1", "s1"), Task("b", "Write email", notes: "mention the cafe"), Task("c", "Plan trip") };
        Assert.Equal(["a"], FocusTaskCatalog.Choices(tasks, Projects, Sections, "WRITE design").Select(c => c.Id));
        Assert.Equal(["a", "b"], FocusTaskCatalog.Choices(tasks, Projects, Sections, "cafe write").Select(c => c.Id));
        Assert.Empty(FocusTaskCatalog.Choices(tasks, Projects, Sections, "nothing here"));
        Assert.Equal(3, FocusTaskCatalog.Choices(tasks, Projects, Sections, "   ").Count);
    }
}
