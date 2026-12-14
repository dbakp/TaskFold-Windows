using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;

namespace Taskfold.App.Features;

/// <summary>Registers the Rituals (Plan menu) commands with the shell. Each ritual opens as a large dialog.</summary>
public static class RitualsFeature
{
    const double Width = 880, Height = 680;

    public static void Register()
    {
        Add("plan.day", "Plan your day", "Ctrl+Alt+P", () => new PlanDayView(), "Plan your day");
        // On a Day view of today the proposal appears as ghost blocks on its grid (as on the Mac); anywhere else it opens as a dialog.
        Shell.Add("plan.schedule", "Schedule my day", "Plan", "Ctrl+Alt+S", () => { if (!Views.Calendar.CalendarSection.TryStartProposal()) _ = Shell.ShowDialogAsync(new ScheduleMyDayView(), "Schedule my day", Width, Height); });
        Add("plan.week", "Plan your week", "Ctrl+Alt+W", () => new PlanDayView(week: true), "Plan your week");
        Add("plan.reschedule", "Reschedule smartly", null, () => new SmartRescheduleView(), "Reschedule smartly");
        Add("plan.shutdown", "Shut down day", "Ctrl+Alt+E", () => new ShutdownView(), "Shut down day");
        Add("plan.weekly", "Weekly review", null, () => new WeeklyReviewView(), "Weekly review");
        Add("plan.inbox", "Review inbox", null, () => new InboxReviewView(), "Review inbox");
        Add("plan.braindump", "Brain dump", "Ctrl+Alt+B", () => new BrainDumpView(), "Brain dump");
    }

    /// <summary>Opens the Brain dump with a draft already in it (the composer's Ctrl+Shift+B), sorting into <paramref name="project"/> ("" is Inbox).</summary>
    public static void OpenBrainDump(string text, string project)
        => _ = Shell.ShowDialogAsync(new BrainDumpView(text, false, project), "Brain dump", Width, Height);

    static void Add(string id, string title, string? gesture, System.Func<Avalonia.Controls.Control> make, string dialogTitle)
        => Shell.Add(id, title, "Plan", gesture, () => _ = Shell.ShowDialogAsync(make(), dialogTitle, Width, Height), separator: id is "plan.reschedule" or "plan.weekly" or "plan.braindump");
}
