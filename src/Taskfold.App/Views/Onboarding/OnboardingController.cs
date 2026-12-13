using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using Starter = Taskfold.Core.Onboarding;

namespace Taskfold.App.Views.Onboarding;

/// <summary>
/// First run and sign-in follow-ups: the welcome with its starter project, the "bring your tasks over?" offer after the first sync of a
/// signed-in account, and ticking the starter tasks off. Attach once after the app host exists.
/// </summary>
public static class OnboardingController
{
    static bool _attached, _running;

    /// <summary>
    /// Off in the off-screen modes (--capture, --smoke-test), whose fixture workspaces must stay as they are. The self test drives the
    /// first-run check itself with <c>force</c>.
    /// </summary>
    public static bool Automatic { get; set; } = true;

    /// <summary>Starts watching the account. Safe to call more than once and before the host exists.</summary>
    public static void Attach(int attempt = 0)
    {
        if (_attached) return;
        if (AppHost.Current is not { } host)
        {
            if (attempt < 30) DispatcherTimer.RunOnce(() => Attach(attempt + 1), TimeSpan.FromSeconds(1));
            return;
        }
        _attached = true;
        host.AccountChanged += () => { _ = EvaluateAsync(); Data.BackupView.RunDaily(host); };
        host.SyncStateChanged += () => _ = EvaluateAsync();
        Services.CalendarServices.Changed += () => _ = TickAsync(h => Starter.CalendarCompletions(CalendarConnected, h));
        _ = EvaluateAsync();
        Data.BackupView.RunDaily(host);
    }

    static string TransferKey(string account) => "taskfold.localTransfer.v1." + account;

    public static async Task EvaluateAsync(bool force = false)
    {
        if (_running || (!Automatic && !force)) return;
        _running = true;
        try
        {
            var host = AppHost.Current;
            if (host.Mode == AccountMode.Cloud)
            {
                if (host.SyncState.LastSynced is null) return; // wait for the first sync so another device's data is known
                await OfferTransferAsync(host);
                await RegisterPlatformAsync(host);
            }
            if (host.Mode is AccountMode.Local or AccountMode.Cloud) await WelcomeAsync(host);
        }
        catch { /* onboarding must never get in the way */ }
        finally { _running = false; }
    }

    // ---- Bring local tasks over ----

    static async Task OfferTransferAsync(AppHost host)
    {
        var key = TransferKey(host.UserId);
        if (host.Settings.Bool(key) || !host.HasLocalTasks()) return;
        var file = Path.Combine(host.Paths.Cache, "signed-out.json");
        var local = Snapshot.FromJson(Rec.ParseObject(File.ReadAllText(file)));
        var labels = host.Rows("labels").GroupBy(l => l.StrOr("name"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id(), StringComparer.OrdinalIgnoreCase);
        var plan = LocalWorkspaceTransfer.Plan(local, AppHost.LocalUserId, host.UserId, labels);
        if (plan.IsEmpty) { host.Settings.Set(key, true); return; }
        var yes = await Dialogs.ConfirmAsync("Bring your tasks over?",
            $"You have {plan.Summary} on this PC. Copy them into your account so they sync with your other devices? What is on this PC stays as it is.", "Bring them over", cancel: "Keep them separate");
        host.Settings.Set(key, true);
        if (yes && await host.CommitAsync(plan.Mutations)) Shell.Toast?.Invoke($"Brought over {plan.Summary}.");
    }

    // ---- First run: the starter project, "Set up your day", the welcome ----

    static string? PlatformFor(bool local) => local ? null : Starter.PlatformWindows;

    /// <summary>The account's starter flag (profile preferences, also in a local workspace), or null.</summary>
    public static Starter.Flag? FlagOf(AppHost host) => Starter.FlagIn(host.Find("profiles", host.UserId)?["preferences"]);

    /// <summary>A calendar address is added (the Windows way of connecting a calendar).</summary>
    public static bool CalendarConnected => Services.CalendarServices.Subscriptions().Count > 0;

    static async Task WelcomeAsync(AppHost host)
    {
        var local = host.Mode != AccountMode.Cloud;
        if (!local && host.Find("profiles", host.UserId) is null) return; // the account's profile row has not arrived yet
        var flag = FlagOf(host);
        var seen = host.Settings.Bool(AppSettings.OnboardingSeen);
        var projectId = Starter.ProjectId(host.UserId);
        var hasStarter = host.Find("projects", projectId) is not null;

        // A PC that went through the old welcome before the flag lived in the profile: record what it chose, show nothing.
        if (flag is null && seen)
        {
            await WriteFlagAsync(host, hasStarter ? new Starter.Flag(SeededAt: Wire.Instant(DateTimeOffset.Now), Platforms: Platforms(local)) : Starter.SkippedFlag(PlatformFor(local)));
            return;
        }
        var work = Starter.HoldsEstablishedWork(host.Rows("projects"), host.Rows("tasks"), host.UserId);
        switch (Starter.GateFor(flag, work))
        {
            case Starter.Gate.Leave: return;
            case Starter.Gate.Skip:
                // An account with work of its own keeps it exactly as it is; the flag just stops asking.
                await WriteFlagAsync(host, Starter.SkippedFlag(PlatformFor(local)));
                host.Settings.Set(AppSettings.OnboardingSeen, true);
                return;
        }

        if (!await SeedCoreAsync(host, local, reopening: false)) return;
        host.Settings.Set(AppSettings.OnboardingSeen, true);
        _holdToast = true;
        try
        {
            if (!Starter.WorkingHoursSet(host.Find("view_preferences", PreferenceEdits.PlannerRecord))) await SetUpDayAsync(host);
            await ShowWelcomeAsync(host, local);
        }
        finally { _holdToast = false; }
    }

    static string[] Platforms(bool local) => local ? [] : [Starter.PlatformWindows];

    /// <summary>"Set up your day": saves working hours and the start view when the person continues.</summary>
    public static async Task SetUpDayAsync(AppHost host)
    {
        var settings = host.Settings;
        (int Start, int End, string View)? chosen = null;
        var window = Shell.CreateDialog(new Avalonia.Controls.Border(), "Set up your day", 540, 600, fitContent: true);
        window.Content = new SetupDayView((start, end, view) => { chosen = (start, end, view); window.Close(); }, () => window.Close(),
            startIn: settings.String(AppSettings.DefaultView, "today"));
        await Shell.ShowModalAsync(window);
        if (chosen is not { } c) return;
        var row = PreferenceEdits.WorkingHoursRow(host.Find("view_preferences", PreferenceEdits.PlannerRecord), host.UserId, new WorkingHours(c.Start, c.End));
        if (row is not null) await TaskActions.Current.SaveRowAsync("view_preferences", row);
        settings.Set(AppSettings.DefaultView, c.View);
        // Saving ticks the starter task by itself; an unchanged value writes nothing, so make sure it is ticked.
        await TickAsync(_ => [Starter.Key.WorkingHours]);
    }

    /// <summary>The welcome card. "Show me" opens the starter project.</summary>
    public static async Task ShowWelcomeAsync(AppHost host, bool local)
    {
        var choice = "skip";
        var window = Shell.CreateDialog(new Avalonia.Controls.Border(), "Welcome to Taskfold", 480, 640, fitContent: true);
        window.Content = new WelcomeView(local, () => { choice = "show"; window.Close(); }, () => window.Close(), Starter.ProgressOf(host.Rows("tasks"), host.UserId));
        await Shell.ShowModalAsync(window);
        if (choice == "show") OpenStarter(host);
    }

    static void OpenStarter(AppHost host) => Shell.Go(ShellSection.Of(TaskScope.Project(Starter.ProjectId(host.UserId))));

    /// <summary>
    /// Creates the project, its six tasks and the flag. Rows that exist already are left alone; the ids are the same every time.
    /// Working hours and a calendar that are set up already start ticked.
    /// </summary>
    static async Task<bool> SeedCoreAsync(AppHost host, bool local, bool reopening)
    {
        var account = host.UserId;
        var now = DateTimeOffset.Now;
        var done = new HashSet<Starter.Key>();
        if (Starter.WorkingHoursSet(host.Find("view_preferences", PreferenceEdits.PlannerRecord))) done.Add(Starter.Key.WorkingHours);
        if (CalendarConnected) done.Add(Starter.Key.Calendar);
        var plan = Starter.SeedMutations(account, local, host.Today, now, done)
            .Where(m => host.Find(m.Table, m.RecordId) is null).ToList();
        if (plan.Count > 0 && !await host.CommitAsync(plan)) return false;
        var flag = FlagOf(host) ?? new Starter.Flag(SeededAt: Wire.Instant(now));
        flag = flag with { Dismissed = false, Skipped = false, SeededAt = flag.SeededAt ?? Wire.Instant(now) };
        if (!local) flag = Starter.Adding(Starter.PlatformWindows, flag);
        await WriteFlagAsync(host, flag);
        return true;
    }

    /// <summary>
    /// Help > Show starter project and the Settings link: brings a hidden project back, creates it again if it was deleted, forgets that
    /// it was dismissed, and opens it.
    /// </summary>
    public static async Task SeedAsync(AppHost host, bool? local = null)
    {
        local ??= host.Mode != AccountMode.Cloud;
        var project = host.Find("projects", Starter.ProjectId(host.UserId));
        if (project is not null)
        {
            if (project.Bool("is_archived")) await Organize.OrganizeActions.SetArchivedAsync(project, false);
            if (host.Find("projects", Starter.ProjectId(host.UserId))?.Bool("is_archived") == true) return;
            var flag = FlagOf(host);
            if (flag is null || flag.Dismissed || flag.Skipped) await WriteFlagAsync(host, (flag ?? new Starter.Flag(SeededAt: Wire.Instant(DateTimeOffset.Now))) with { Dismissed = false, Skipped = false });
        }
        else if (!await SeedCoreAsync(host, local.Value, reopening: true)) return;
        OpenStarter(host);
    }

    static Task<bool> WriteFlagAsync(AppHost host, Starter.Flag flag)
        => TaskActions.Current.SaveRowAsync("profiles", PreferenceEdits.ProfileWithFlag(host.Find("profiles", host.UserId), host.UserId, flag), null);

    /// <summary>Records that this PC is a platform of the account, so "get Taskfold on your phone" can tick itself off.</summary>
    static async Task RegisterPlatformAsync(AppHost host)
    {
        if (FlagOf(host) is not { } flag || flag.PlatformList.Contains(Starter.PlatformWindows)) return;
        await WriteFlagAsync(host, Starter.Adding(Starter.PlatformWindows, flag));
    }

    // ---- Hide and delete ----

    /// <summary>The "…" menu's Hide: archives the project and remembers that it was dismissed.</summary>
    public static async Task HideAsync(AppHost host)
    {
        if (host.Find("projects", Starter.ProjectId(host.UserId)) is not { } project) return;
        await WriteFlagAsync(host, (FlagOf(host) ?? new Starter.Flag(SeededAt: Wire.Instant(DateTimeOffset.Now))) with { Dismissed = true });
        await Organize.OrganizeActions.SetArchivedAsync(project, true);
        Shell.Toast?.Invoke("Starter project hidden. Bring it back from Help > Show starter project.");
    }

    /// <summary>Asks, then deletes the starter project. Returns whether it was deleted.</summary>
    public static async Task<bool> ConfirmDeleteAsync(AppHost host)
    {
        if (!await Organize.ConfirmDialog.AskAsync("Delete the starter project?",
            "This removes its six tasks. Tasks you added to it move to the Inbox. You can bring it back from Help > Show starter project.", "Delete project", true, true)) return false;
        await DeleteAsync(host);
        return true;
    }

    /// <summary>Removes the six starter tasks (and anything under them) and the project. Tasks the person added to it move to the Inbox.</summary>
    public static async Task DeleteAsync(AppHost host)
    {
        var account = host.UserId;
        if (host.Find("projects", Starter.ProjectId(account)) is not { } project) return;
        await WriteFlagAsync(host, (FlagOf(host) ?? new Starter.Flag(SeededAt: Wire.Instant(DateTimeOffset.Now))) with { Dismissed = true });
        var all = host.Rows("tasks").ToList();
        var tree = new TaskTree(all);
        var doomed = new List<JsonObject>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in all.Where(t => Starter.KeyForTask(t.Id(), account) is not null))
            foreach (var row in tree.Descendants(task.Id()).AsEnumerable().Reverse().Append(task))
                if (seen.Add(row.Id())) doomed.Add(row);
        var remaining = all.Where(t => !seen.Contains(t.Id())).ToList();
        var plan = ProjectDeletion.Plan(project, remaining, host.Rows("sections"), host.Rows("projects"), host.Rows("favorites"));
        var edits = doomed.Select(t => RowEdit.Delete(t)).Concat(plan.Edits).ToList();
        if (await TaskActions.Current.RunAsync(edits, "Deleted project", OrganizeEdits.Inverse(edits)) && Shell.Model?.Section.Scope?.Id?.Equals(project.Id(), StringComparison.OrdinalIgnoreCase) == true)
            Shell.Go(ShellSection.Of(TaskScope.Today));
    }

    // ---- Ticking starter tasks ----

    static readonly System.Threading.SemaphoreSlim Ticking = new(1, 1);
    static bool _holdToast;

    /// <summary>
    /// Call with every batch of committed changes (TaskActions does this once the owner wires it). Ticks off starter tasks the batch completes
    /// and says so. Does nothing for accounts without a live starter project.
    /// </summary>
    public static Task ObserveAsync(IEnumerable<Mutation> changes)
    {
        var batch = changes.ToList();
        return TickAsync(open =>
        {
            var host = AppHost.Current;
            return Starter.Completions(batch, host.UserId, open, host.Today, FlagOf(host)?.PlatformList);
        });
    }

    /// <summary>Quick Add created a task: the "add your first task" step ticks when its text carried a date, a time or a priority.</summary>
    public static Task ObserveQuickAddAsync(string taskId, IReadOnlyList<string> groups)
        => TickAsync(open => Starter.QuickAddCompletions(taskId, AppHost.Current.UserId, groups, open));

    /// <summary>Completes the starter tasks <paramref name="pick"/> names among the open ones, then toasts once.</summary>
    static async Task TickAsync(Func<ISet<Starter.Key>, IEnumerable<Starter.Key>> pick)
    {
        await Ticking.WaitAsync();
        try
        {
            var host = AppHost.Current;
            var account = host.UserId;
            if (FlagOf(host) is { Dismissed: true } or { Skipped: true }) return;
            if (host.Find("projects", Starter.ProjectId(account)) is null) return;
            var done = Starter.ProgressOf(host.Rows("tasks"), account).Done;
            var open = Starter.Keys.Where(k => !done.Contains(k)).ToHashSet();
            if (open.Count == 0) return;
            var ticked = new List<Starter.Key>();
            foreach (var key in pick(open))
                if (host.Find("tasks", Starter.TaskId(account, key)) is { } task && !task.Bool("completed"))
                {
                    await TaskActions.Current.ToggleAsync(task);
                    ticked.Add(key);
                }
            if (ticked.Count > 0 && !_holdToast) Shell.Toast?.Invoke(Starter.ToastLine(ticked[0], done.Count + ticked.Count));
        }
        catch { /* a missed tick is harmless */ }
        finally { Ticking.Release(); }
    }
}
