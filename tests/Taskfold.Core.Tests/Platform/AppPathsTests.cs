using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class AppPathsTests
{
    private static Func<string, string?> Env(params (string, string)[] values)
    {
        var map = values.ToDictionary(v => v.Item1, v => v.Item2);
        return k => map.GetValueOrDefault(k);
    }

    [Fact]
    public void Windows_UsesLocalAppData()
    {
        var p = AppPaths.Resolve(HostPlatform.Windows, Env(("LOCALAPPDATA", "/lad")), "/home");
        Assert.Equal(Path.Combine("/lad", "Taskfold"), p.Root);
        Assert.Equal(Path.Combine(p.Root, "settings.json"), p.SettingsFile);
        Assert.Equal(Path.Combine(p.Root, "Secrets"), p.Secrets);
    }

    [Fact]
    public void Windows_FallsBackToHomeWhenLocalAppDataMissing() =>
        Assert.Equal(Path.Combine("/home", "AppData", "Local", "Taskfold"), AppPaths.Resolve(HostPlatform.Windows, Env(), "/home").Root);

    [Fact]
    public void MacOs_UsesDevFolder() =>
        Assert.Equal(Path.Combine("/h", "Library", "Application Support", "TaskfoldWindowsDev"), AppPaths.Resolve(HostPlatform.MacOS, Env(), "/h").Root);

    [Fact]
    public void Linux_HonoursXdg()
    {
        Assert.Equal(Path.Combine("/xdg", "Taskfold"), AppPaths.Resolve(HostPlatform.Linux, Env(("XDG_DATA_HOME", "/xdg")), "/h").Root);
        Assert.Equal(Path.Combine("/h", ".local", "share", "Taskfold"), AppPaths.Resolve(HostPlatform.Linux, Env(), "/h").Root);
    }

    [Theory]
    [InlineData(HostPlatform.Windows)]
    [InlineData(HostPlatform.MacOS)]
    [InlineData(HostPlatform.Linux)]
    public void OverrideWinsEverywhere(HostPlatform platform) =>
        Assert.Equal("/override", AppPaths.Resolve(platform, Env((AppPaths.OverrideEnvVar, " /override ")), "/h").Root);

    [Fact]
    public void EnsureCreated_MakesAllFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-paths-" + Guid.NewGuid().ToString("N"));
        try
        {
            var p = new AppPaths(root);
            p.EnsureCreated();
            p.EnsureCreated();
            foreach (var dir in new[] { p.Root, p.Cache, p.Backups, p.Logs, p.Secrets }) Assert.True(Directory.Exists(dir));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
