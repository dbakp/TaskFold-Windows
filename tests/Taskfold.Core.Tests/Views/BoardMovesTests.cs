using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Views;

public class BoardMovesTests
{
    [Fact]
    public void Dropping_on_the_same_column_or_overdue_changes_nothing()
    {
        var day = LayoutColumnKind.OfDay("2026-12-07");
        Assert.Null(BoardMoves.Drop(day, day));
        Assert.Null(BoardMoves.Drop(day, LayoutColumnKind.Overdue));
    }

    [Fact]
    public void Dropping_on_a_day_schedules_it()
        => Assert.Equal(new BoardMove("2026-12-08", false, null, null), BoardMoves.Drop(LayoutColumnKind.OfDay("2026-12-07"), LayoutColumnKind.OfDay("2026-12-08")));

    [Fact]
    public void Dropping_on_a_section_moves_into_it_and_no_section_clears_it()
    {
        Assert.Equal(new BoardMove(null, true, "p1", "s2"), BoardMoves.Drop(LayoutColumnKind.OfSection("p1", "s1"), LayoutColumnKind.OfSection("p1", "s2")));
        Assert.Equal(new BoardMove(null, true, "p1", null), BoardMoves.Drop(LayoutColumnKind.OfSection("p1", "s1"), LayoutColumnKind.OfSection("p1", "")));
    }

    [Fact]
    public void Dropping_on_the_inbox_column_moves_to_the_inbox()
        => Assert.Equal(new BoardMove(null, true, null, null), BoardMoves.Drop(LayoutColumnKind.OfProject("p1"), LayoutColumnKind.OfProject("")));

    [Fact]
    public void Defaults_follow_the_column_and_scope()
    {
        Assert.Equal("2026-12-08", BoardMoves.Defaults(LayoutColumnKind.OfDay("2026-12-08"), TaskScope.Upcoming, "2026-12-05").Str("due_date"));
        var section = BoardMoves.Defaults(LayoutColumnKind.OfSection("p1", "s9"), TaskScope.Project("p1"), "2026-12-05");
        Assert.Equal("p1", section.Str("project_id")); Assert.Equal("s9", section.Str("section_id"));
        var today = BoardMoves.Defaults(LayoutColumnKind.OfProject("p2"), TaskScope.Today, "2026-12-05");
        Assert.Equal("p2", today.Str("project_id")); Assert.Equal("2026-12-05", today.Str("due_date"));
        Assert.Empty(BoardMoves.Defaults(LayoutColumnKind.OfProject(""), TaskScope.Inbox, "2026-12-05"));
        Assert.Equal("l1", BoardMoves.Defaults(LayoutColumnKind.OfProject(""), TaskScope.Label("l1"), "x")["labels"]![0]!.GetValue<string>());
    }

    [Fact]
    public void ColumnOf_finds_the_holder()
    {
        var a = new JsonObject { ["id"] = "a" }; var b = new JsonObject { ["id"] = "b" };
        var cols = new[] { new LayoutColumn { Id = "1", Tasks = [a] }, new LayoutColumn { Id = "2", Tasks = [b] } };
        Assert.Equal("2", BoardMoves.ColumnOf(cols, b)!.Id);
        Assert.Null(BoardMoves.ColumnOf(cols, new JsonObject { ["id"] = "z" }));
    }
}
