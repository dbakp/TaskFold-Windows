using System;
using System.IO;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// One place that creates every platform service with the right implementation for the host OS. On Windows the
/// services use the real registry, DPAPI, WinRT toasts; elsewhere they are in-memory or file based fallbacks.
/// </summary>
public static class PlatformServices
{
    /// <summary>Display name shown on toasts and in Windows' notification settings.</summary>
    public const string DisplayName = "Taskfold";

    /// <summary>Full path of the running executable (null when unknown).</summary>
    public static string? ExecutablePath => Environment.ProcessPath;

    /// <summary>The per-user registry on Windows, an in-memory store elsewhere (so registration code is harmless on a Mac).</summary>
    public static IRegistryStore CreateRegistry() =>
        OperatingSystem.IsWindows() ? new WindowsRegistryStore() : new MemoryRegistryStore();

    /// <summary>The <c>taskfold://</c> scheme registration service.</summary>
    public static ProtocolRegistration CreateProtocolRegistration() => new(CreateRegistry());

    /// <summary>The "Open at sign-in" service.</summary>
    public static StartupRegistration CreateStartupRegistration() => new(CreateRegistry());

    /// <summary>The single-instance guard. Pass the UI-thread dispatcher; the second process allows the first to take the foreground.</summary>
    public static SingleInstance CreateSingleInstance(Action<Action>? uiDispatcher = null) =>
        new(SingleInstanceId(), uiDispatcher) { Forwarded = WindowChrome.AllowAnyProcessToSetForeground };

    /// <summary>"Taskfold", or a name derived from <c>TASKFOLD_DATA_DIR</c> so a development copy with its own data never forwards to the real app.</summary>
    public static string SingleInstanceId()
    {
        var over = Environment.GetEnvironmentVariable(AppPaths.OverrideEnvVar);
        return string.IsNullOrWhiteSpace(over) ? "Taskfold" : "Taskfold-" + Digest.Sha256Hex(over.Trim())[..8];
    }

    /// <summary>Registers <c>taskfold://</c> for this exe (per user, only when it differs). Skipped with a data-dir override and off Windows.</summary>
    public static void RegisterProtocolIfNeeded()
    {
        if (!OperatingSystem.IsWindows() || ExecutablePath is not { } exe) return;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.OverrideEnvVar))) return;
        try { CreateProtocolRegistration().Register(exe); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            System.Diagnostics.Debug.WriteLine("Protocol registration failed: " + ex.Message);
        }
    }

    /// <summary>The secret vault under <paramref name="paths"/>: DPAPI-encrypted on Windows, 0600 files elsewhere.</summary>
    public static ISecretVault CreateSecretVault(AppPaths paths) =>
        new FileSecretVault(paths.Secrets, OperatingSystem.IsWindows() ? new DpapiProtector() : new PlainSecretProtector());

    /// <summary>
    /// The notifier: WinRT toasts on Windows (WINDOWS build), otherwise a console fallback.
    /// <paramref name="uiDispatcher"/> marshals <see cref="INotifier.Activated"/> to the UI thread.
    /// </summary>
    public static INotifier CreateNotifier(Action<Action>? uiDispatcher = null)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WinRtToastNotifier(uiDispatcher);
#endif
        return new ConsoleNotifier();
    }

    /// <summary>
    /// Registers the toast identity (AUMID under HKCU\Software\Classes\AppUserModelId) and sets it as this process's
    /// explicit AppUserModelID. Call first thing in Main, before any window or notification. No-op off Windows.
    /// </summary>
    /// <param name="iconPath">Optional path of a PNG/ICO shown on toasts.</param>
    public static void InitializeIdentity(string? iconPath = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var icon = iconPath ?? Path.Combine(AppContext.BaseDirectory, "Taskfold.ico");
            new AppUserModelIdRegistration(new WindowsRegistryStore()).Register(DisplayName, File.Exists(icon) ? icon : null);
            Win32.SetCurrentProcessExplicitAppUserModelID(AppUserModelIdRegistration.Aumid);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            System.Diagnostics.Debug.WriteLine("AUMID registration failed: " + ex.Message);
        }
    }
}
