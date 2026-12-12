using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class TaskbarBadgeTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(-3, "")]
    [InlineData(1, "1")]
    [InlineData(42, "42")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    [InlineData(5000, "99+")]
    public void TextCapsAtNinetyNine(int count, string text) => Assert.Equal(text, TaskbarBadge.Text(count));

    [Fact]
    public void DescriptionIsSpoken()
    {
        Assert.Equal("", TaskbarBadge.Description(0));
        Assert.Equal("1 task today", TaskbarBadge.Description(1));
        Assert.Equal("12 tasks today", TaskbarBadge.Description(12));
    }

    [Fact]
    public void IsOffByDefaultBecauseTheMacHasNoDockBadge() => Assert.False(TaskbarBadge.OnByDefault);

    [Fact]
    public void CountIsTheTrayDigestTotal()
    {
        var rows = new List<JsonObject>
        {
            new() { ["id"] = "a", ["title"] = "A", ["due_date"] = "2026-12-11" },
            new() { ["id"] = "b", ["title"] = "B", ["due_date"] = "2026-12-12" },
            new() { ["id"] = "c", ["title"] = "C", ["due_date"] = "2026-12-12", ["completed"] = true },
        };
        Assert.Equal(2, TaskbarBadge.Count(TrayDigest.Build(rows, "2026-12-12", "UTC")));
    }
}
