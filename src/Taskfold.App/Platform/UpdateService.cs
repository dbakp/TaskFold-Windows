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

    static async Task RunAsync(AppSettings settings)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            DateTime? last = DateTime.TryParse(settings.String(LastCheckSetting), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToUniversalTime() : null;
            if (!IsDue(last, DateTime.UtcNow, settings.Bool(AutoCheckSetting, true))) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var info = await UpdateCheckers.Current.CheckAsync(cts.Token).ConfigureAwait(false);
            settings.Set(LastCheckSetting, DateTime.UtcNow.ToString("O"));
            if (info is not null) Banners.Show(Key, $"Taskfold {info.Version} is available.", "Download", () => Open(info.Url));
        }
        catch (Exception) { /* an update check never bothers the user */ }
    }

    static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
    }
}
