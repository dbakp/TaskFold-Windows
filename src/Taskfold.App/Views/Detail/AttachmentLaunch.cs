using System;
using System.IO;
using System.Threading.Tasks;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The one place an attachment's file is handed to the system. Only documents, images and media (<see cref="AttachmentSafety"/>) open in their
/// default app; anything else (a program, script, shortcut or installer, however it got here) never launches: its folder is shown instead.
/// </summary>
public static class AttachmentLaunch
{
    /// <summary>The message shown when a file is not opened.</summary>
    public const string NotOpened = "This kind of file is not opened from here.";

    /// <summary>Opens <paramref name="path"/> when its type is allowed; otherwise shows its folder (or just says so). True when the file itself was opened.</summary>
    public static bool OpenFile(string path)
    {
        if (AttachmentSafety.IsSafeToOpen(path)) { ExternalOpen.Open(path); return true; }
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder && Directory.Exists(folder))
        {
            ExternalOpen.Open(folder);
            Shell.Toast?.Invoke(NotOpened + " Showing its folder instead.");
        }
        else Shell.Toast?.Invoke(NotOpened);
        return false;
    }

    /// <summary>Writes the bytes into their own temporary folder under the attachment's name and opens that file (subject to <see cref="OpenFile"/>).</summary>
    public static async Task OpenBytesAsync(string name, byte[] data, string folderPrefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), folderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, CommentImages.SafeFileName(name));
        try
        {
            await File.WriteAllBytesAsync(path, data);
            OpenFile(path);
        }
        catch (Exception)
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
            throw new FeatureFailure("This attachment cannot be opened.");
        }
    }
}
