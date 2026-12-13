using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// Last line of defence. An exception nobody caught is written to a local log under <c>%LOCALAPPDATA%\Taskfold\Logs</c> (nothing is
/// uploaded), pending state is flushed, and when the app can carry on it does, with a calm notice instead of disappearing.
/// The log holds the version, the Windows build and the stack trace with the user's folder name removed; no task content.
/// </summary>
public static class CrashHandler
{
    const string PendingMarker = "crash.pending";
    const int KeepLogs = 20;
    static int _installed;
    static DateTime _windowStart;
    static int _inWindow;

    /// <summary>Saves what is in flight (window placement, settings). Set by the lifecycle; must be quick and never throw.</summary>
    public static Action? Flush { get; set; }
    /// <summary>Where logs go (a test points it elsewhere).</summary>
    public static string LogFolder { get; set; } = "";

    public static void Install(AppPaths paths)
    {
        if (System.Threading.Interlocked.Exchange(ref _installed, 1) == 1) return;
        LogFolder = paths.Logs;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var path = Record(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error"), "AppDomain", fatal: e.IsTerminating);
            SafeFlush();
            if (path is not null && e.IsTerminating) TryWrite(Path.Combine(LogFolder, PendingMarker), Path.GetFileName(path));
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Record(e.Exception, "UnobservedTask", fatal: false); e.SetObserved(); };
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            var path = Record(e.Exception, "UI", fatal: false);
            SafeFlush();
            if (TooManyRecently()) return; // a loop of failures: let it end rather than spin
            e.Handled = true;
            Notice(path);
        };
    }

    /// <summary>On start: tells the user when the last run ended in a crash (once), with a way to the log.</summary>
    public static void OfferRecovery()
    {
        try
        {
            var marker = Path.Combine(LogFolder, PendingMarker);
            if (!File.Exists(marker)) return;
            File.Delete(marker);
            Banners.Show("crash", "Taskfold closed unexpectedly last time. Your tasks were saved.", "Open log folder", OpenLogFolder);
        }
        catch (Exception) { /* a notice is optional */ }
    }

    static void Notice(string? logPath)
        => Banners.Show("crash", "Something went wrong, but your tasks are safe. You can keep working.", "Open log folder", OpenLogFolder);

    public static void OpenLogFolder()
    {
        try { if (!string.IsNullOrEmpty(LogFolder)) Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true }); }
        catch (Exception) { /* nothing to do */ }
    }

    static void SafeFlush() { try { Flush?.Invoke(); } catch (Exception) { /* already failing */ } }

    static bool TooManyRecently()
    {
        var now = DateTime.UtcNow;
        if (now - _windowStart > TimeSpan.FromSeconds(10)) { _windowStart = now; _inWindow = 0; }
        return ++_inWindow > 5;
    }

    /// <summary>Writes one crash log; returns its path, or null when it could not be written.</summary>
    public static string? Record(Exception ex, string source, bool fatal)
    {
        try
        {
            if (string.IsNullOrEmpty(LogFolder)) return null;
            Directory.CreateDirectory(LogFolder);
            var path = Path.Combine(LogFolder, $"crash-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture)}.log");
            File.WriteAllText(path, Format(ex, source, fatal, DateTime.UtcNow, Version, Environment.OSVersion.VersionString));
            Prune(LogFolder);
            return path;
        }
        catch (Exception) { return null; }
    }

    static string Version => typeof(CrashHandler).Assembly.GetName().Version?.ToString(3) ?? "unknown";

    /// <summary>The text of a crash log. The user's profile folder is replaced so the file holds no personal path.</summary>
    public static string Format(Exception ex, string source, bool fatal, DateTime utc, string version, string os)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Taskfold crash log");
        sb.AppendLine($"Time (UTC): {utc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}");
        sb.AppendLine($"Version: {version}");
        sb.AppendLine($"Windows: {os}");
        sb.AppendLine($"Source: {source}{(fatal ? " (fatal)" : "")}");
        sb.AppendLine();
        sb.AppendLine(Redact(ex.ToString()));
        return sb.ToString();
    }

    public static string Redact(string text)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile)) text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        var user = Environment.UserName;
        if (user.Length > 2) text = text.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        // An exception message can quote what it choked on (a parse error shows the text), so an address or a token in it is removed too.
        text = Secrets.Replace(text, "<removed>");
        return text;
    }

    static readonly System.Text.RegularExpressions.Regex Secrets = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}"   // e-mail addresses
        + @"|\beyJ[A-Za-z0-9_\-]{8,}(\.[A-Za-z0-9_\-]+){0,2}" // JSON web tokens (sessions, API keys)
        + @"|(?i:bearer)\s+[A-Za-z0-9._~+/\-]+=*",              // Authorization headers
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    static void Prune(string folder)
    {
        foreach (var old in new DirectoryInfo(folder).GetFiles("crash-*.log").OrderByDescending(f => f.Name).Skip(KeepLogs))
            try { old.Delete(); } catch (Exception) { }
    }

    static void TryWrite(string path, string text) { try { File.WriteAllText(path, text); } catch (Exception) { } }
}
