using Taskfold.App.Services;
using Taskfold.Core;
using Taskfold.App.Views.Detail;

namespace Taskfold.App.Features;

/// <summary>Registers the task detail editor and its Task-menu commands with the shell.</summary>
public static class DetailFeature
{
    public static void Register()
    {
        Shell.Detail = id => new TaskDetailView(id);

        static bool Open() => TaskDetailView.Current is not null;
        Shell.Add("detail.complete", "Complete Task", "Task", "Ctrl+Enter", () => TaskDetailView.Current?.Complete(), Open);
        Shell.Add("detail.duplicate", "Duplicate Task", "Task", "Ctrl+Shift+D", () => TaskDetailView.Current?.Duplicate(), Open, separator: true);
        Shell.Add("detail.someday", "Move to Someday", "Task", null, () => TaskDetailView.Current?.ToggleSomeday(), Open);
        Shell.Add("detail.title", "Rename Task", "Task", "F2", () => TaskDetailView.Current?.FocusTitle(), Open);
        Shell.Add("detail.delete", "Delete Task…", "Task", null, () => TaskDetailView.Current?.RequestDelete(), Open, separator: true);

        // Task type, structure and notes (Mac: Task menu and the inspector's ⋯ menu).
        static bool Attached() => TaskDetailView.Current is { IsDetached: false };
        static bool Idle() => TaskDetailView.Current is { EditingNotes: false };
        Shell.Add("detail.kind.task", "Type: Task", "Task", null, () => TaskDetailView.Current?.SetTaskKind(false), Open, separator: true);
        Shell.Add("detail.kind.heading", "Type: Heading", "Task", null, () => TaskDetailView.Current?.SetTaskKind(true), Open);
        Shell.Add("detail.indent", "Indent", "Task", "Ctrl+OemCloseBrackets", () => _ = TaskDetailView.Current?.IndentAsync(), Open);
        Shell.Add("detail.outdent", "Outdent", "Task", "Ctrl+OemOpenBrackets", () => _ = TaskDetailView.Current?.OutdentAsync(), Open);
        Shell.Add("detail.maketask", "Make it a Task", "Task", null, () => _ = TaskDetailView.Current?.MakeTaskAsync(), Open);
        Shell.Add("detail.window", "Open in a Window", "Task", "Ctrl+O", () => TaskDetailView.Current?.Detach(), Attached, separator: true);
        Shell.Add("detail.next", "Next Task", "Task", "Ctrl+Down", () => TaskDetailView.Current?.OpenAdjacent(1), () => Attached() && Idle());
        Shell.Add("detail.previous", "Previous Task", "Task", "Ctrl+Up", () => TaskDetailView.Current?.OpenAdjacent(-1), () => Attached() && Idle());
        Shell.Add("detail.format", "Format Notes…", "Task", null, () => _ = TaskDetailView.Current?.FormatNotes(), Open, separator: true);
        Shell.Add("detail.style.body", "Text Style: Body", "Task", null, () => TaskDetailView.Current?.ApplyNoteStyle(NoteParagraphStyle.Body), Open);
        Shell.Add("detail.style.h1", "Text Style: Heading 1", "Task", null, () => TaskDetailView.Current?.ApplyNoteStyle(NoteParagraphStyle.Heading1), Open);
        Shell.Add("detail.style.h2", "Text Style: Heading 2", "Task", null, () => TaskDetailView.Current?.ApplyNoteStyle(NoteParagraphStyle.Heading2), Open);
        Shell.Add("detail.style.h3", "Text Style: Heading 3", "Task", null, () => TaskDetailView.Current?.ApplyNoteStyle(NoteParagraphStyle.Heading3), Open);
        Shell.Add("detail.pin", "Pin Note", "Task", null, () => TaskDetailView.Current?.SetPinned(true), Open, separator: true);
        Shell.Add("detail.unpin", "Unpin Note", "Task", null, () => TaskDetailView.Current?.SetPinned(false), Open);
        Shell.Add("view.pinnednotes", "Pinned Notes…", "View", null, () => _ = PinnedNotesView.ShowAsync(), separator: true);
    }
}
