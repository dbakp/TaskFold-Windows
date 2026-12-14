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
        TaskActions.QuickAdded += (id, groups) => _ = Views.Onboarding.OnboardingController.ObserveQuickAddAsync(id, groups);
        Features.DetailFeature.Register();
        Features.CalendarFeature.Register();
        Features.OrganizeFeature.Register();
        Features.RitualsFeature.Register();
        Features.DailyFeature.Register();
        Features.AppChromeFeature.Register();
        Features.PlatformFeature.Register();
        Features.CloudFeature.Register();
        Features.DragPlanFeature.Register();
        Features.VoiceFeature.Register();
        Features.PlanningFeature.Register();
        Features.TeamsFeature.Register();
        Features.RowPartsFeature.Register();
        Features.SelectionCommandsFeature.Register();
    }

    static void Core()
    {
        Shell.Add("task.new", "New task", "File", "Ctrl+N", () => Shell.FocusCapture?.Invoke());
        Shell.Add("edit.undo", "Undo", "Edit", "Ctrl+Z", () => _ = TaskActions.Current.UndoAsync(), () => TaskActions.Current.CanUndo, dynamicTitle: () => TaskActions.Current.UndoLabel is { } l ? "Undo " + l : "Undo");
        Shell.Add("edit.redo", "Redo", "Edit", "Ctrl+Y", () => _ = TaskActions.Current.RedoAsync(), () => TaskActions.Current.CanRedo, dynamicTitle: () => TaskActions.Current.RedoLabel is { } l ? "Redo " + l : "Redo");
        Shell.Add("app.sync", "Sync now", "File", "Ctrl+R", () => AppHost.Current.SyncNow());
        // Alt+1..5 (the Mac's Cmd+1..5): Ctrl+1..4 belong to the list (priority), Ctrl+Alt+1..3 to the layouts.
        Shell.Add("go.today", "Today", "Go", "Alt+D1", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Today)));
        Shell.Add("go.inbox", "Inbox", "Go", "Alt+D2", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Inbox)));
        Shell.Add("go.upcoming", "Upcoming", "Go", "Alt+D3", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.Upcoming)));
        Shell.Add("go.calendar", "Calendar", "Go", "Alt+D4", () => Shell.Go(new Models.ShellSection(Models.SectionKind.Calendar)));
        Shell.Add("go.all", "All tasks", "Go", "Alt+D5", () => Shell.Go(Models.ShellSection.Of(Taskfold.Core.TaskScope.All)));
    }
}
