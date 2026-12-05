using System;
using System.IO;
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
        _ = EvaluateAsync();
        Data.BackupView.RunDaily(host);
    }

    static string TransferKey(string account) => "taskfold.localTransfer.v1." + account;

    public static async Task EvaluateAsync()
    {
        if (_running) return;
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

    // ---- Welcome and the starter project ----

    static async Task WelcomeAsync(AppHost host)
    {
        if (host.Settings.Bool(AppSettings.OnboardingSeen)) return;
        var local = host.Mode != AccountMode.Cloud;
        var profile = local ? null : host.Find("profiles", host.UserId);
        if (!local && (Starter.FlagIn(profile?["preferences"]) is not null || host.Rows("tasks").Count > 0)) { host.Settings.Set(AppSettings.OnboardingSeen, true); return; }
        if (local && host.Rows("tasks").Count > 0) { host.Settings.Set(AppSettings.OnboardingSeen, true); return; }

        var choice = "skip";
        var window = Dialogs.Make("Welcome", new Avalonia.Controls.Border(), 460);
        window.Content = new WelcomeView(local, () => { choice = "show"; window.Close(); }, () => window.Close());
        await Dialogs.ShowAsync(window);
        host.Settings.Set(AppSettings.OnboardingSeen, true);

        if (choice == "show") await SeedAsync(host, local);
        else if (!local) await WriteFlagAsync(host, new Starter.Flag(Skipped: true, Platforms: [Starter.PlatformWindows]));
    }

    /// <summary>Creates the starter project (also used by Help ▸ Show Starter Project) and opens it.</summary>
    public static async Task SeedAsync(AppHost host, bool? local = null)
    {
        local ??= host.Mode != AccountMode.Cloud;
        var now = DateTimeOffset.Now;
        if (!await host.CommitAsync(Starter.SeedMutations(host.UserId, local.Value, host.Today, now))) return;
        if (!local.Value) await WriteFlagAsync(host, new Starter.Flag(SeededAt: Wire.Instant(now), Platforms: [Starter.PlatformWindows]));
        Shell.Go(ShellSection.FromKey("project:" + Starter.ProjectId(host.UserId)));
    }

    static Task<bool> WriteFlagAsync(AppHost host, Starter.Flag flag)
        => TaskActions.Current.SaveRowAsync("profiles", PreferenceEdits.ProfileWithFlag(host.Find("profiles", host.UserId), host.UserId, flag), null);

    /// <summary>Records that this PC is a platform of the account, so "get Taskfold on another device" can tick itself off.</summary>
    static async Task RegisterPlatformAsync(AppHost host)
    {
        var profile = host.Find("profiles", host.UserId);
        if (Starter.FlagIn(profile?["preferences"]) is not { } flag || flag.PlatformList.Contains(Starter.PlatformWindows)) return;
        await WriteFlagAsync(host, Starter.Adding(Starter.PlatformWindows, flag));
    }

    // ---- Ticking starter tasks ----

    /// <summary>
    /// Call with every batch of committed changes (TaskActions does this once the owner wires it). Ticks off starter tasks the batch completes
    /// and says so. Does nothing for accounts without a starter project.
    /// </summary>
    public static async Task ObserveAsync(System.Collections.Generic.IEnumerable<Mutation> changes)
    {
        try
        {
            var host = AppHost.Current;
            var account = host.UserId;
            var tasks = host.Rows("tasks");
            if (!tasks.Any(t => t.Id().Equals(Starter.ProjectId(account), StringComparison.OrdinalIgnoreCase)) && !tasks.Any(t => Starter.KeyForTask(t.Id(), account) is not null)) return;
            var done = Starter.ProgressOf(tasks, account).Done;
            var open = Starter.Keys.Where(k => !done.Contains(k)).ToHashSet();
            if (open.Count == 0) return;
            var platforms = Starter.FlagIn(host.Find("profiles", account)?["preferences"])?.PlatformList;
            foreach (var key in Starter.Completions(changes, account, open, host.Today, platforms))
                if (tasks.FirstOrDefault(t => Starter.KeyForTask(t.Id(), account) == key) is { } task && !task.Bool("completed"))
                {
                    await TaskActions.Current.ToggleAsync(task);
                    Shell.Toast?.Invoke(Starter.Celebration(key));
                }
        }
        catch { /* a missed tick is harmless */ }
    }
}
