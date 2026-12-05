using Taskfold.App.Services;

namespace Taskfold.App;

/// <summary>Registers every feature screen and command with the shell. Called once at startup.</summary>
public static class FeatureRegistry
{
    static bool _done;

    public static void Register()
    {
        if (_done) return;
        _done = true;
        Core();
        var observing = false;
        TaskActions.Sent += async changes =>
        {
            if (observing) return;
            observing = true;
            try { await Views.Onboarding.OnboardingController.ObserveAsync(changes); } finally { observing = false; }
        };
        Features.DetailFeature.Register();
        Features.CalendarFeature.Register();
        Features.OrganizeFeature.Register();
        Features.RitualsFeature.Register();
        Features.DailyFeature.Register();
        Features.AppChromeFeature.Register();
        Features.PlatformFeature.Register();
        Features.CloudFeature.Register();
    }

    static void Core()
    {
        Shell.Add("task.new", "New Task", "File", "Ctrl+N", () => Shell.FocusCapture?.Invoke());
        Shell.Add("edit.undo", "Undo", "Edit", "Ctrl+Z", () => _ = TaskActions.Current.UndoAsync(), () => TaskActions.Current.CanUndo);
        Shell.Add("app.sync", "Sync Now", "File", "Ctrl+R", () => AppHost.Current.SyncNow());
        Shell.Add("go.inbox", "Inbox", "Go", "Ctrl+D1", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Inbox)));
        Shell.Add("go.today", "Today", "Go", "Ctrl+D2", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Today)));
        Shell.Add("go.upcoming", "Upcoming", "Go", "Ctrl+D3", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Upcoming)));
        Shell.Add("go.calendar", "Calendar", "Go", "Ctrl+D4", () => Shell.Go(new Models.ShellSection(Models.SectionKind.Calendar)));
        Shell.Add("go.all", "All Tasks", "Go", "Ctrl+D5", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.All)));
    }
}
