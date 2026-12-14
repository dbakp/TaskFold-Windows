using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Views.Data;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// The daily recovery copy (the Mac's <c>scheduleDailyBackup</c>). It is on unless turned off. A copy is made at launch and after sign-in when none was made
/// in the last day, and a timer keeps checking while the app stays open, because the app often runs for weeks. A failure is kept as <see cref="Warning"/>
/// for Back up and restore to show, and cleared by the next copy that works.
/// </summary>
public static class DailyBackup
{
    /// <summary>The setting's key (Back up and restore and Settings ▸ Data both write it).</summary>
    public const string SettingKey = "dailyBackups.enabled";

    /// <summary>How often the open app asks whether a copy is due. A copy is only made when none was made in the last 24 hours.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(30);

    static Timer? _timer;
    static int _running;

    /// <summary>How many times a copy was asked for (self tests count the timer's ticks).</summary>
    public static int Checks { get; private set; }

    /// <summary>Daily copies are on by default, as on the Mac: a person who keeps their life in the app gets a safety net without finding a switch.</summary>
    public static bool Enabled(AppSettings settings) => settings.Bool(SettingKey, true);

    /// <summary>"Daily backup could not be saved: …" after a failed copy; null when the last one worked.</summary>
    public static string? Warning { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="Warning"/> changed.</summary>
    public static event Action? WarningChanged;

    /// <summary>Makes a copy now when one is due, then checks again every <paramref name="every"/> for as long as the app runs.</summary>
    public static void Start(AppHost host, TimeSpan? every = null)
    {
        _timer?.Dispose();
        // A clock timer that posts to the UI thread (not a DispatcherTimer), so the check runs on the same footing in the app and in the off-screen tests.
        var interval = every ?? CheckEvery;
        _timer = new Timer(_ => Dispatcher.UIThread.Post(() => _ = RunIfDueAsync(host)), null, interval, interval);

        _ = RunIfDueAsync(host);
    }

    /// <summary>Stops the timer (self tests, and quitting).</summary>
    public static void Stop() { _timer?.Dispose(); _timer = null; }

    /// <summary>True while the timer is running.</summary>
    public static bool Running => _timer is not null;

    /// <summary>Makes today's copy when the setting is on, a workspace with tasks is open and none was made in the last 24 hours. True when a copy was saved.</summary>
    public static async Task<bool> RunIfDueAsync(AppHost host)
    {
        Checks++;
        if (!Enabled(host.Settings) || host.Mode == AccountMode.SignedOut || string.IsNullOrEmpty(host.UserId)) return false;
        if (Interlocked.Exchange(ref _running, 1) == 1) return false;
        try
        {
            var snapshot = host.Snapshot;
            if (snapshot.RowsOf("tasks").Count == 0) return false;
            var vault = BackupView.Vault(host);
            var user = host.UserId;
            // Reading the copies, encrypting and writing the file happen off the UI thread: the snapshot is never mutated, only replaced.
            var saved = await Task.Run(() =>
            {
                if (!vault.DailyDue()) return false;
                vault.Save(snapshot, "Daily");
                return true;
            }).ConfigureAwait(true);
            if (host.UserId == user) Say(null);
            return saved;
        }
        catch (Exception e)
        {
            Say("Daily backup could not be saved: " + e.Message);
            return false;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    static void Say(string? warning)
    {
        if (Warning == warning) return;
        Warning = warning;
        WarningChanged?.Invoke();
    }
}
