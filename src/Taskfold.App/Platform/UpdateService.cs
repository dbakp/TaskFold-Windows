using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;

namespace Taskfold.App.Platform;

/// <summary>
/// The quiet update check: at most once a day, a minute after start, never in previews or tests (only <c>AppLifecycle</c> calls it).
/// A newer release shows an "Update available" notice with a Download button that opens the release page. Nothing installs by itself.
/// </summary>
public static class UpdateService
{
    public const string Key = "update";
    public const string LastCheckSetting = "updates.lastCheckedUtc";
    public const string AutoCheckSetting = "updates.autoCheck";
    /// <summary>The newest version whose notice the user dismissed; its notice is not shown again (a newer one is).</summary>
    public const string DismissedSetting = "updates.dismissedVersion";

    public static string CurrentVersion
    {
        get
        {
            var v = typeof(UpdateService).Assembly.GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
        }
    }

    /// <summary>Whether a check is due: switched on (default) and not run in the last 24 hours.</summary>
    public static bool IsDue(DateTime? lastUtc, DateTime nowUtc, bool enabled) => enabled && (lastUtc is null || nowUtc - lastUtc.Value >= TimeSpan.FromHours(24));

    public static void StartDaily(AppSettings settings)
    {
        UpdateCheckers.Current = new GitHubUpdateChecker(CurrentVersion);
        _ = RunAsync(settings);
    }

    /// <summary>Whether to show the notice for <paramref name="version"/>: not when the user already dismissed that version or a newer one.</summary>
    public static bool ShouldAnnounce(string version, string? dismissed)
        => !(GitHubUpdateChecker.TryParseVersion(dismissed ?? "", out var seen) && GitHubUpdateChecker.TryParseVersion(version, out var found) && found.CompareTo(seen) <= 0);

    static async Task RunAsync(AppSettings settings)
    {
        // A minute after start, then again every few hours for as long as the app stays open (it lives in the tray for days):
        // IsDue still lets only one network check through per 24 hours.
        await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        while (true)
        {
            await CheckOnceAsync(settings).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromHours(4)).ConfigureAwait(false);
        }
    }

    static async Task CheckOnceAsync(AppSettings settings)
    {
        try
        {
            DateTime? last = DateTime.TryParse(settings.String(LastCheckSetting), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToUniversalTime() : null;
            if (!IsDue(last, DateTime.UtcNow, settings.Bool(AutoCheckSetting, true))) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var info = await UpdateCheckers.Current.CheckAsync(cts.Token).ConfigureAwait(false);
            settings.Set(LastCheckSetting, DateTime.UtcNow.ToString("O"));
            if (info is not null && ShouldAnnounce(info.Version, settings.String(DismissedSetting)))
                Banners.Show(Key, $"Taskfold {info.Version} is available.", "Download", () => Open(info.Url), dismissed: () => settings.Set(DismissedSetting, info.Version));
        }
        catch (Exception) { /* an update check never bothers the user */ }
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
    }
}
