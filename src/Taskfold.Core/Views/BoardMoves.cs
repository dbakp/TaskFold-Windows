using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What dropping a card on another board column changes.</summary>
/// <param name="Day">The new planned day (a day column), or null.</param>
/// <param name="MovesProject">True when the card moves to another project or section (a project or section column).</param>
/// <param name="ProjectId">Target project; null is the Inbox.</param>
/// <param name="SectionId">Target section; null is no section.</param>
public sealed record BoardMove(string? Day, bool MovesProject, string? ProjectId, string? SectionId);

/// <summary>Pure rules for the board layout: what a drop does and what a card added at the foot of a column starts with.</summary>
public static class BoardMoves
{
    /// <summary>The change for dropping a card from one column on another; null when nothing changes (same column, the Overdue column, an unknown kind).</summary>
    public static BoardMove? Drop(LayoutColumnKind from, LayoutColumnKind to)
    {
        if (from == to) return null;
        return to.Type switch
        {
            "day" => new BoardMove(to.Day, false, null, null),
            "section" => new BoardMove(null, true, to.Project.Length > 0 ? to.Project : null, to.Section.Length > 0 ? to.Section : null),
            "project" => new BoardMove(null, true, to.Project.Length > 0 ? to.Project : null, null),
            _ => null,
        };
    }

    /// <summary>Fields for a task added at the foot of a column: the day, or the project and section the column stands for.</summary>
    public static JsonObject Defaults(LayoutColumnKind column, TaskScope scope, string today)
    {
        var fields = new JsonObject();
        switch (column.Type)
        {
            case "day": fields["due_date"] = column.Day; break;
            case "section":
                if (column.Project.Length > 0) fields["project_id"] = column.Project;
                if (column.Section.Length > 0) fields["section_id"] = column.Section;
                break;
            case "project": if (column.Project.Length > 0) fields["project_id"] = column.Project; break;
        }
        if (scope.Kind == TaskScopeKind.Today && column.Type == "project") fields["due_date"] = today;
        if (scope.Kind == TaskScopeKind.Label && column.Type == "project") fields["labels"] = new JsonArray(scope.Id);
        return fields;
    }

    /// <summary>The column a task sits in for a set of columns (by id), or null.</summary>
    public static LayoutColumn? ColumnOf(IEnumerable<LayoutColumn> columns, JsonObject task)
        => columns.FirstOrDefault(c => c.Tasks.Any(t => t.Id() == task.Id()));
}
