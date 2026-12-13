using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Taskfold.Core.Tests;

public class MultiLineCaptureTests
{
    private const string Owner = "owner";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    // Stand-in for the Quick Add parser: understands "tomorrow" (next day of Now) and "p1" for these tests only.
    private static MultiLineParse Stub(string title, JsonObject draft, DateTimeOffset now)
    {
        var t = draft.Clone(); var words = title.Split(' ').ToList();
        if (words.Remove("tomorrow")) t["due_date"] = now.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (words.Remove("p1")) t["priority"] = 1;
        t["title"] = string.Join(" ", words);
        return new MultiLineParse(t, Array.Empty<string>());
    }

    [Fact]
    public void BulkCaptureInheritsChoicesWithoutCopyingIdentityOrContent()
    {
        var defaults = new Dictionary<string, JsonNode?>
        {
            ["id"] = "old", ["user_id"] = "other", ["task_generation"] = "old-generation", ["project_id"] = "work", ["section_id"] = "next", ["assigned_to"] = Owner,
            ["due_date"] = "2026-11-03", ["priority"] = 2, ["labels"] = new JsonArray("client"), ["duration_minutes"] = 25, ["completed"] = true,
            ["description"] = "Private original", ["subtasks"] = new JsonArray("old child")
        };
        var rows = MultiLineCapture.Preview("First task\nSecond task", Owner, "work", false, defaults).Select(l => l.Task).ToList();
        Assert.Equal(2, rows.Select(r => r.Id()).Distinct().Count());
        foreach (var row in rows)
        {
            Assert.NotEqual("old", row.Id()); Assert.Equal(Owner, row.StrOr("user_id")); Assert.NotEqual("old-generation", row.StrOr("task_generation"));
            Assert.Equal("next", row.StrOr("section_id")); Assert.Equal(Owner, row.StrOr("assigned_to"));
            Assert.Equal("2026-11-03", row.StrOr("due_date")); Assert.Equal(2, row.Int("priority"));
            Assert.True(Rec.Same(row["labels"], new JsonArray("client"))); Assert.Equal(25, row.Int("duration_minutes"));
            Assert.False(row.Bool("completed")); Assert.Equal("", row.StrOr("description")); Assert.False(row.ContainsKey("subtasks"));
        }
    }

    [Fact]
    public void PerLineChoicesOverrideInheritedPlanning()
    {
        var defaults = new Dictionary<string, JsonNode?> { ["due_date"] = "2026-11-03", ["priority"] = 3 };
        var now = DateTimeOffset.Parse("2026-11-03T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var rows = MultiLineCapture.Preview("Call tomorrow p1\nWrite draft", Owner, "", true, defaults, now, (t, d) => Stub(t, d, now)).Select(l => l.Task).ToList();
        Assert.Equal("2026-11-04", rows[0].StrOr("due_date")); Assert.Equal(1, rows[0].Int("priority"));
        Assert.Equal("2026-11-03", rows[1].StrOr("due_date")); Assert.Equal(3, rows[1].Int("priority"));
    }

    [Fact]
    public void ChangingProjectNeverCarriesOldSectionOrAssignee()
    {
        var defaults = new Dictionary<string, JsonNode?> { ["project_id"] = "work", ["section_id"] = "next", ["assigned_to"] = Owner };
        var row = MultiLineCapture.Preview("Write draft", Owner, "home", false, defaults)[0].Task;
        Assert.Equal("home", row.StrOr("project_id")); Assert.Equal("", row.StrOr("section_id")); Assert.Equal("", row.StrOr("assigned_to"));
    }

    [Fact]
    public void ReviewStripsListMarkersKeepsBlankLinesOutAndParsesDates()
    {
        var lines = MultiLineCapture.Preview("- Prepare brief p1\r\n\r\n2. Book room tomorrow\n• [x] Send notes", Owner, "", true, null, Now, (t, d) => Stub(t, d, Now));
        Assert.Equal(new[] { "Prepare brief", "Book room", "Send notes" }, lines.Select(l => l.Task.StrOr("title")).ToArray());
        Assert.Equal(1, lines[0].Task.Int("priority")); Assert.Equal("2026-10-21", lines[1].Task.StrOr("due_date"));
        Assert.All(lines, l => Assert.False(l.Task.Bool("completed")));
        Assert.Equal(3, lines.Select(l => l.Task.Id()).Distinct().Count());
    }

    [Fact]
    public void LiteralModeRetainsSchedulingWordsAndLimitsFailBeforeWriting()
    {
        var lines = MultiLineCapture.Preview("Plan tomorrow p1", Owner, "", false, null, null, (t, d) => Stub(t, d, Now));
        Assert.Equal("Plan tomorrow p1", lines[0].Task.StrOr("title")); Assert.True(lines[0].Task.IsNull("due_date"));
        Assert.Throws<MultiLineCaptureFailure>(() => MultiLineCapture.Preview(string.Join("\n", Enumerable.Repeat("Task", 201)), Owner));
        Assert.Empty(MultiLineCapture.Preview("\n \n", Owner));
        Assert.Throws<MultiLineCaptureFailure>(() => MultiLineCapture.Preview(new string('x', 100_001), Owner));
    }

    [Fact]
    public void WindowsLineEndingsKeepTheActualSourceLineNumbers()
        => Assert.Equal(new[] { 1, 2, 4 }, MultiLineCapture.Preview("First task\r\nSecond task\r\n\r\nFourth line", Owner).Select(l => l.Number).ToArray());
}
