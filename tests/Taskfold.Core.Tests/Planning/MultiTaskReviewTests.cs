using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests;

public class MultiTaskReviewTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TextsAgreeInNumber()
    {
        Assert.Equal("Review 1 task", MultiTaskReview.Heading(1));
        Assert.Equal("Add 3 tasks", MultiTaskReview.AddButton(3));
        Assert.Equal("Added 2 tasks", MultiTaskReview.Label(2));
        Assert.Equal("1 reminder", MultiTaskReview.Count(1, "reminder"));
    }

    [Fact]
    public void DetailsListEveryValueThatWillBeSaved()
    {
        var task = MultiLineCapture.NewTask("me", "p1", Now);
        task["title"] = "Buy milk"; task["section_id"] = "s1"; task["due_date"] = "2026-11-03"; task["due_time"] = "09:30:00"; task["priority"] = 2;
        task["deadline_date"] = "2026-11-10"; task["duration_minutes"] = 20; task["is_recurring"] = true; task["labels"] = new JsonArray("l1", "lx");
        var text = MultiTaskReview.Details(task, id => id == "p1" ? "Home" : null, id => id == "s1" ? "Shopping" : null, id => id == "l1" ? "errand" : null);
        Assert.Equal("Home · Shopping · 2026-11-03 09:30 · Priority 2 · Deadline 2026-11-10 · 20 min · Repeats · @errand · @lx", text);
    }

    [Fact]
    public void DetailsOfAPlainLineIsJustTheInbox()
    {
        var task = MultiLineCapture.NewTask("me", "", Now);
        Assert.Equal("Inbox", MultiTaskReview.Details(task, _ => null, _ => null, _ => null));
        task["project_id"] = "gone";
        Assert.Equal("Inbox", MultiTaskReview.Details(task, _ => null, _ => null, _ => null));
    }

    [Fact]
    public void RowsKeepThePasteOrderAndTrimTitles()
    {
        var lines = MultiLineCapture.Preview("- one\n\n[ ] two\n3. three", "me", "", false, null, Now);
        Assert.Equal(new[] { 1, 3, 4 }, lines.Select(l => l.Number));
        lines[1].Task["title"] = "  two edited  ";
        var rows = MultiTaskReview.Rows(lines.Select(l => l.Task), Now);
        Assert.Equal(new[] { "one", "two edited", "three" }, rows.Select(r => r.StrOr("title")));
        Assert.Equal(3, rows.Select(r => r.StrOr("created_at")).Distinct().Count());
        Assert.True(string.CompareOrdinal(rows[0].StrOr("created_at"), rows[2].StrOr("created_at")) < 0);
        Assert.All(rows, r => Assert.NotEqual("", r.Id()));
    }

    [Fact]
    public void CannotAddNothingOrABlankTitle()
    {
        Assert.False(MultiTaskReview.CanAdd(new List<JsonObject>()));
        var task = MultiLineCapture.NewTask("me", "", Now);
        Assert.False(MultiTaskReview.CanAdd(new[] { task }));
        task["title"] = "x";
        Assert.True(MultiTaskReview.CanAdd(new[] { task }));
    }
}
