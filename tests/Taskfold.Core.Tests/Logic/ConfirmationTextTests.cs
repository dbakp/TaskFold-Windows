using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests;

public class ConfirmationTextTests
{
    [Fact]
    public void NamesTheTaskOrCountsSeveral()
    {
        Assert.Equal("Completed “Write report”", ConfirmationText.Completed(["Write report"]));
        Assert.Equal("Completed 3 tasks", ConfirmationText.Completed(["a", "b", "c"]));
        Assert.Equal("Reopened “Write report”", ConfirmationText.Reopened(["Write report"]));
        Assert.Equal("Deleted “X”", ConfirmationText.Deleted(["X"]));
        Assert.Equal("Deleted 2 tasks", ConfirmationText.Deleted(["a", "b"]));
    }

    [Fact]
    public void NamesTheDestination()
    {
        Assert.Equal("Moved to Tomorrow", ConfirmationText.MovedTo(1, "Tomorrow"));
        Assert.Equal("Moved 3 tasks to Work", ConfirmationText.MovedTo(3, "Work"));
        Assert.Equal("Added to Today", ConfirmationText.AddedTo("Today"));
    }

    [Fact]
    public void LongTitlesAreCutAtTheTail()
    {
        var text = ConfirmationText.Completed([new string('a', 80)]);
        Assert.StartsWith("Completed “aaaa", text);
        Assert.EndsWith("…”", text);
        Assert.True(text.Length < 60);
        Assert.Equal("“Untitled task”".Replace("“", "").Replace("”", ""), ConfirmationText.Quoted("  "));
    }

    [Fact]
    public void PriorityWords()
    {
        Assert.Equal("Priority 1 set", ConfirmationText.Priority(1));
        Assert.Equal("Priority cleared", ConfirmationText.Priority(4));
        Assert.Equal("Removed dates", ConfirmationText.RemovedDates(2));
    }
}
