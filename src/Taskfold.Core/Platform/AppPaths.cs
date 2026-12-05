namespace Taskfold.Core;

/// <summary>Operating systems the path logic distinguishes.</summary>
public enum HostPlatform
{
    /// <summary>Microsoft Windows.</summary>
    Windows,
    /// <summary>Apple macOS (development fallback).</summary>
    MacOS,
    /// <summary>Linux and other Unix systems.</summary>
    Linux,
}

/// <summary>
/// Where Taskfold keeps its files. Windows: <c>%LOCALAPPDATA%\Taskfold</c>. macOS (development only):
/// <c>~/Library/Application Support/TaskfoldWindowsDev</c>. Linux: <c>$XDG_DATA_HOME/Taskfold</c> or
/// <c>~/.local/share/Taskfold</c>. The environment variable <c>TASKFOLD_DATA_DIR</c> overrides the root
/// everywhere (tests, previews). Constructing this type never touches the disk; call <see cref="EnsureCreated"/>.
/// </summary>
public sealed class AppPaths
{
    /// <summary>Name of the environment variable that overrides the data root.</summary>
    public const string OverrideEnvVar = "TASKFOLD_DATA_DIR";

    private static readonly Lazy<AppPaths> current = new(() => Resolve());

    /// <summary>Paths for the running process, resolved once from the real environment.</summary>
    public static AppPaths Current => current.Value;

    /// <summary>Creates the paths for an explicit root folder.</summary>
    public AppPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = root;
    }

    /// <summary>The data root.</summary>
    public string Root { get; }
    /// <summary>Disposable caches (images, parsed data).</summary>
    public string Cache => Path.Combine(Root, "Cache");
    /// <summary>Local backups of the task store.</summary>
    public string Backups => Path.Combine(Root, "Backups");
    /// <summary>Log files.</summary>
    public string Logs => Path.Combine(Root, "Logs");
    /// <summary>Per-key secret files (see <see cref="FileSecretVault"/>).</summary>
    public string Secrets => Path.Combine(Root, "Secrets");
    /// <summary>The user settings file.</summary>
    public string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>Creates the root and every subfolder (idempotent).</summary>
    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Cache, Backups, Logs, Secrets })
            Directory.CreateDirectory(dir);
    }

    /// <summary>Resolves paths from the real process environment.</summary>
    public static AppPaths Resolve() => Resolve(CurrentPlatform(), Environment.GetEnvironmentVariable,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Resolves paths for any platform from an environment lookup; pure, used by tests.</summary>
    /// <param name="platform">The host OS.</param>
    /// <param name="getEnv">Environment variable lookup (null when unset).</param>
    /// <param name="home">The user's home folder.</param>
    public static AppPaths Resolve(HostPlatform platform, Func<string, string?> getEnv, string home)
    {
        var over = getEnv(OverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(over)) return new AppPaths(over.Trim());

        switch (platform)
        {
            case HostPlatform.Windows:
            {
                var local = getEnv("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(local)) local = Path.Combine(home, "AppData", "Local");
                return new AppPaths(Path.Combine(local, "Taskfold"));
            }
            case HostPlatform.MacOS:
                return new AppPaths(Path.Combine(home, "Library", "Application Support", "TaskfoldWindowsDev"));
            default:
            {
                var xdg = getEnv("XDG_DATA_HOME");
                var baseDir = string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".local", "share") : xdg;
                return new AppPaths(Path.Combine(baseDir, "Taskfold"));
            }
        }
    }

    private static HostPlatform CurrentPlatform() =>
        OperatingSystem.IsWindows() ? HostPlatform.Windows : OperatingSystem.IsMacOS() ? HostPlatform.MacOS : HostPlatform.Linux;
}
