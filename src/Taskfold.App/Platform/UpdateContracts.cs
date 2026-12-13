using System.Threading;
using System.Threading.Tasks;

namespace Taskfold.App.Views.Settings;

// NOTE for merging: package C's Views/Settings/UpdateCheck.cs declares the same three types. Keep one copy.

/// <summary>Asks where Taskfold stands against the newest release. Never throws for network problems: returns null.</summary>
public interface IUpdateChecker
{
    /// <summary>The newer release, or null when this build is current, the check failed or it is switched off.</summary>
    Task<UpdateInfo?> CheckAsync(CancellationToken ct);
}

/// <summary>A release newer than the running app.</summary>
public sealed record UpdateInfo(string Version, string Url, string? Notes);

/// <summary>The checker the app uses. The real app sets the GitHub one at startup; previews and tests keep the offline one.</summary>
public static class UpdateCheckers
{
    /// <summary>Never reaches the network.</summary>
    public sealed class Offline : IUpdateChecker
    {
        public Task<UpdateInfo?> CheckAsync(CancellationToken ct) => Task.FromResult<UpdateInfo?>(null);
    }

    public static IUpdateChecker Current { get; set; } = new Offline();
}
