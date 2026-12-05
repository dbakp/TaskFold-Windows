using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the pure parts of PrintDocumentTests.</summary>
public class PrintDocumentTests
{
    static JsonObject Task(string id, string title, params (string, JsonNode?)[] extra) => R.O(new (string, JsonNode?)[] { ("id", id), ("user_id", "u"), ("title", title), ("completed", false) }.Concat(extra).ToArray());
    static readonly JsonObject Project = R.O(("id", "p"), ("name", "Home"));
    static readonly JsonObject Label = R.O(("id", "l"), ("name", "errand"));

    static PrintDocument Doc(params JsonObject[] tasks) => PrintDocument.Capture("Today", "3 tasks", [("Group", tasks)], [Project], [Label]);

    [Fact]
    public void MetadataListsProjectPriorityDueAndLabels()
    {
        var doc = Doc(Task("a", "Milk", ("project_id", "p"), ("priority", 2), ("due_date", "2026-03-01"), ("due_time", "09:00"), ("time_zone", "Europe/Copenhagen"), ("labels", R.A("l")), ("duration_minutes", 15)));
        Assert.Equal("Home · P2 · Due 2026-03-01 09:00 Europe/Copenhagen · 15 min · @errand", doc.Groups[0].Items[0].Metadata);
    }

    [Fact]
    public void UntitledAndCountAreHandled()
    {
        var doc = Doc(Task("a", ""), Task("a", "dup"));
        Assert.Equal("Untitled task", doc.Groups[0].Items[0].Title);
        Assert.Equal(1, doc.Count);
    }

    [Fact]
    public void TooManyItemsAreRefused()
    {
        var tasks = Enumerable.Range(0, 10_001).Select(i => Task("t" + i, "x")).ToArray();
        Assert.Throws<FeatureFailure>(() => Doc(tasks));
    }

    [Fact]
    public void CsvHasMarkerHeaderAndEscapedFormulas()
    {
        var doc = Doc(Task("a", "=SUM(1)", ("description", "n"), ("priority", 1), ("labels", R.A("l"))));
        var csv = TaskRowCsv.Make(doc);
        var text = Encoding.UTF8.GetString(csv.Data);
        Assert.StartsWith("\"Taskfold format\",\"Row reference\"", text);
        Assert.EndsWith("\r\n", text);
        Assert.Contains("\"'=SUM(1)\"", text);
        Assert.Contains("[\"\"errand\"\"]", text);
        Assert.Equal("row-1", csv.Rows[0][1]);
        Assert.Equal("task", csv.Rows[0][5]);
    }

    [Fact]
    public void CsvRefusesBadNumbersAndNoteOnly()
    {
        Assert.Throws<FeatureFailure>(() => TaskRowCsv.Make(Doc(Task("a", "x", ("priority", 9)))));
        var note = PrintDocument.Capture("n", "", [("", [Task("a", "x")])], [], [], noteOnly: true);
        Assert.Throws<FeatureFailure>(() => TaskRowCsv.Make(note));
    }

    [Fact]
    public void UnreadableLabelBlocksCsv()
    {
        Assert.Throws<FeatureFailure>(() => TaskRowCsv.Make(Doc(Task("a", "x", ("labels", R.A("missing"))))));
    }

    [Fact]
    public void NestedItemsReferenceTheirParentRow()
    {
        var parent = Task("a", "Parent"); var child = Task("b", "Child");
        var options = new PrintOptions { Children = id => id == "a" ? [child] : [], Parent = id => id == "b" ? "a" : null };
        var doc = PrintDocument.Capture("t", "", [("", [parent])], [], [], options: options);
        var csv = TaskRowCsv.Make(doc);
        Assert.Equal("row-1", csv.Rows[1][2]);
        Assert.Equal("Parent", csv.Rows[1][4]);
        Assert.Single(TaskRowCsv.Make(doc, checklists: false).Rows);
    }

    [Fact]
    public void EscapeRoundTrips()
    {
        foreach (var v in new[] { "=1", "+x", "-x", "@a", "'quoted", "  =x", "plain" })
            Assert.Equal(v, WorkflowTemplateCsv.Unescape(WorkflowTemplateCsv.Escape(v)));
        Assert.Equal("plain", WorkflowTemplateCsv.Escape("plain"));
    }

    [Fact]
    public void HtmlEscapesAndHonoursNotes()
    {
        var doc = Doc(Task("a", "<b>", ("description", "line")));
        var html = PrintHtml.Render(doc, notes: false);
        Assert.Contains("&lt;b&gt;", html); Assert.DoesNotContain("line", html);
        Assert.Contains("line", PrintHtml.Render(doc));
    }
}
