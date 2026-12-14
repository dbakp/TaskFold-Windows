using System.Collections.Generic;
using System.Text.Json.Nodes;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Models;

/// <summary>
/// What a task carries besides its title and date: repeats, a reminder, a blocker or a wait, comments, attachments. The list row and every
/// card (board, calendar, day panel) read the same facts from here, so a new indicator reaches every view at once.
/// </summary>
public sealed record TaskIndicators(bool IsRecurring, bool HasReminder, int CommentCount, int AttachmentCount, string BlockedTip, bool BlockedIsWaiting)
{
    public static readonly TaskIndicators None = new(false, false, 0, 0, "", false);

    public bool HasBlocked => BlockedTip.Length > 0;
    public bool HasComments => CommentCount > 0;
    public bool HasAttachments => AttachmentCount > 0;
    public string CommentsTip => CommentsText(CommentCount);
    public string AttachmentsTip => AttachmentsText(AttachmentCount);
    public Symbol BlockedSymbol => BlockedIsWaiting ? Symbol.HourglassHalf : Symbol.LockClosed;
    public bool Any => IsRecurring || HasReminder || HasBlocked || HasComments || HasAttachments;

    public static string CommentsText(int count) => count == 1 ? "1 comment" : count + " comments";
    public static string AttachmentsText(int count) => count == 1 ? "1 attachment" : count + " attachments";

    /// <summary>The indicators of one task; <paramref name="dependencies"/> says what blocks it (null: nothing is known to).</summary>
    public static TaskIndicators Of(JsonObject task, TaskDependencies.DependencyIndex? dependencies)
    {
        var blocked = dependencies is null ? TaskDependencies.Indicator([], task.Str("waiting_on")) : TaskDependencies.Indicator(dependencies.Lines(task.Id()), task.Str("waiting_on"));
        return new(task.Bool("is_recurring"), (task.Arr("reminder_specs")?.Count ?? 0) > 0, task.Arr("comments")?.Count ?? 0, task.Arr("attachments")?.Count ?? 0,
            blocked?.Label ?? "", blocked?.Symbol == "hourglass");
    }

    /// <summary>An index of every task's blockers, for views that have no list model (the calendar, the day panel).</summary>
    public static TaskDependencies.DependencyIndex Index(AppHost host)
        => new(host.Rows("tasks"), host.Rows("task_dependencies"));
}
