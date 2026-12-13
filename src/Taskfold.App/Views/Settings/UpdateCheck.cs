using System.Threading;
using System.Threading.Tasks;

namespace Taskfold.App.Views.Settings;

/// <summary>What a newer release looks like to the About page.</summary>
public sealed record UpdateInfo(string Version, string Url, string? Notes);

/// <summary>Looks for a newer release. Returns null when this build is current.</summary>
public interface IUpdateChecker
{
    Task<UpdateInfo?> CheckAsync(CancellationToken ct);
}

/// <summary>The checker About uses. Null means this build cannot check (the button explains it); tests assign a fake.</summary>
public static class UpdateCheckers
{
    public static IUpdateChecker? Current { get; set; }
}
