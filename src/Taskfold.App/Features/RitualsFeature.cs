using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;

namespace Taskfold.App.Features;

/// <summary>Registers the Rituals (Plan menu) commands with the shell. Each ritual opens as a large dialog.</summary>
public static class RitualsFeature
{
    const double Width = 880, Height = 680;

    public static void Register()
    {
        Add("plan.day", "Plan Your Day", "Ctrl+Alt+P", () => new PlanDayView(), "Plan Your Day");
        Add("plan.schedule", "Schedule My Day", "Ctrl+Alt+S", () => new ScheduleMyDayView(), "Schedule My Day");
        Add("plan.week", "Plan Your Week", "Ctrl+Alt+W", () => new PlanDayView(week: true), "Plan Your Week");
        Add("plan.reschedule", "Reschedule Smartly", null, () => new SmartRescheduleView(), "Reschedule Smartly");
        Add("plan.shutdown", "Shut Down Day", "Ctrl+Alt+E", () => new ShutdownView(), "Shut Down Day");
        Add("plan.weekly", "Weekly Review", null, () => new WeeklyReviewView(), "Weekly Review");
        Add("plan.inbox", "Review Inbox", null, () => new InboxReviewView(), "Review Inbox");
        Add("plan.braindump", "Brain Dump", "Ctrl+Alt+B", () => new BrainDumpView(), "Brain Dump");
    }

    static void Add(string id, string title, string? gesture, System.Func<Avalonia.Controls.Control> make, string dialogTitle)
        => Shell.Add(id, title, "Plan", gesture, () => _ = Shell.ShowDialogAsync(make(), dialogTitle, Width, Height), separator: id is "plan.reschedule" or "plan.weekly" or "plan.braindump");
}
