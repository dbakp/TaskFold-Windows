using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// Taskbar jump list ("New Task", "Open Today"). DOCUMENTED STUB: the task definitions and arguments are final, but the
/// ICustomDestinationList / IShellLinkW COM interop is not written because it cannot be exercised without Windows.
/// </summary>
/// <remarks>
/// To implement: CoCreateInstance(CLSID_DestinationList {77F10CF0-3DB5-4966-B520-B7C54FD35ED6}), BeginList, add an
/// EnumerableObjectCollection (CLSID_EnumerableObjectCollection {2D3468C1-36A7-43B6-AC24-D3F02FD9607A}) of IShellLinkW
/// entries (path = exe, arguments below, title via PKEY_Title {F29F85E0-4FF9-1068-AB91-08002B27B3D9}, 2), AddUserTasks, CommitList.
/// The process must have its explicit AppUserModelID set first (see <see cref="PlatformServices.InitializeIdentity"/>).
/// Arguments are handled by <see cref="LaunchArguments"/> in the single running instance. Until then the tray menu
/// is the place for these shortcuts.
/// </remarks>
public static class JumpList
{
    /// <summary>The planned tasks: title and command-line arguments.</summary>
    public static readonly (string Title, string Arguments)[] Tasks =
    {
        ("New Task", "--quick-add"),
        ("Open Today", TaskfoldLink.TodayUrl),
    };

    /// <summary>Would register the jump list tasks; currently always false (not implemented).</summary>
    public static bool TryUpdate(string exePath) => false;
}
