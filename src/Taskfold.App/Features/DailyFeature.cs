using System.Linq;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// Registers the Daily screens and commands with the shell: the Today header (day ring, now/next, plan and shut down
/// prompts), focus and Pomodoro, Habits, Insights, Project pulse, Momentum and the completion craft moments.
/// </summary>
public static class DailyFeature
{
    public static void Register()
    {
        // Point the habit seam at the real recurrence engine.
        DailyServices.HabitRules = DailyServices.Wired();
        FocusService.Instance.EnsureAttached();
        Celebration.Start();

        Shell.TodayHeader = _ => new TodayHeaderView();
        Shell.Sections[SectionKind.Habits] = () => new HabitsView();

        Shell.Add("task.focus", "Start focus on task", "Task", null, () => { if (SelectedTaskId() is { } id) FocusOn(id); else Shell.Toast?.Invoke("Select a task to focus on."); });
        Shell.Add("focus.open", "Focus…", "Plan", "Ctrl+Alt+F", OpenFocus);
        Shell.Add("focus.toggle", "Pause or resume Focus", "Plan", null, () =>
        {
            var f = FocusService.Instance;
            if (f.Cycle is { Phase: not PomodoroPhase.Work } c) { if (c.Stage == PomodoroStage.Paused) f.ResumeBreak(); else f.PauseBreak(); return; }
            _ = f.Active?.Status == FocusStatus.Paused ? f.ResumeAsync() : f.PauseAsync();
        }, () => FocusService.Instance.IsActive);
        Shell.Add("focus.finish", "Finish focus", "Plan", null, () => _ = FocusService.Instance.FinishAsync(), () => FocusService.Instance.IsActive);
        Shell.Add("habit.new", "New habit…", "Plan", null, () => _ = HabitEditor.ShowAsync(null), separator: true);
        Shell.Add("go.habits", "Habits", "Go", null, () => Shell.Go(new ShellSection(SectionKind.Habits)));
        Shell.Add("view.insights", "Insights", "View", null, () => _ = Shell.ShowDialogAsync(new InsightsView(), "Insights", 700, 760), separator: true);
        Shell.Add("view.momentum", "Momentum", "View", null, () => _ = Shell.ShowDialogAsync(MomentumOnly(), "Momentum", 560, 520));
        Shell.Add("view.pulse", "Project pulse", "View", null, () => _ = Shell.ShowDialogAsync(new PulseView(CurrentProject()), "Project pulse", 700, 760));
    }

    /// <summary>Starts a focus session on a task with the default length (the Pomodoro work length, else the estimate, else 25 minutes).</summary>
    public static void FocusOn(string taskId)
    {
        var focus = FocusService.Instance;
        focus.EnsureAttached();
        // A timer is already running: the chooser asks before replacing it, like the Mac's "Replace the current session?".
        if (focus.IsActive) { OpenSheet(taskId); return; }
        var pomodoro = focus.Mode == PomodoroMode.Pomodoro;
        _ = Start();
        async System.Threading.Tasks.Task Start()
        {
            if (await focus.StartAsync(taskId, focus.SuggestedMinutes(taskId), pomodoro)) FocusWindow.Ensure();
        }
    }

    static void OpenFocus()
    {
        if (FocusService.Instance.IsActive) { FocusWindow.Ensure(); return; }
        OpenSheet(SelectedTaskId());
    }

    /// <summary>The Focus sheet (searchable task chooser, length, start), with the task preselected.</summary>
    public static void OpenSheet(string? taskId) => _ = Shell.ShowDialogAsync(new FocusSheet(taskId), "Focus session", 460, 680);

    static Avalonia.Controls.Control MomentumOnly()
    {
        var host = AppHost.Current;
        var goals = DailyServices.Goals(host);
        var reading = Views.Daily.InsightsSource.Read(host, goals, System.DateTimeOffset.Now);
        return new Avalonia.Controls.Border { Padding = new Avalonia.Thickness(24), Child = new MomentumCard(host, reading, goals, () => Shell.Run("view.insights")) };
    }

    static string? CurrentProject() => Shell.Model?.Scope is { Kind: TaskScopeKind.Project } scope ? scope.Id : null;

    /// <summary>The first selected task of the list on screen, else the task open in the inspector.</summary>
    static string? SelectedTaskId()
    {
        var workspace = Shell.Window?.GetVisualDescendants().OfType<WorkspaceView>().FirstOrDefault();
        return workspace?.SelectedTasks.FirstOrDefault()?.Id() ?? workspace?.OpenTaskId;
    }
}
