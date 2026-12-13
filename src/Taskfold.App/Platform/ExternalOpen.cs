using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Taskfold.App.Platform;

/// <summary>
/// Opens a link, file or folder with its Windows default app. Off-screen renders and the self test set <see cref="Suppressed"/>:
/// then nothing is started and the request is only recorded, so a test never leaves a browser or Explorer window running
/// (on a clean build machine that window becomes a child process that keeps the run from ending).
/// </summary>
public static class ExternalOpen
{
    public static bool Suppressed { get; set; }

    /// <summary>What a suppressed run asked to open, newest last.</summary>
    public static List<string> Requests { get; } = [];

    /// <summary>Opens <paramref name="target"/>; throws what Process.Start throws (callers decide how to report it).</summary>
    public static void Open(string target)
    {
        if (Suppressed) { lock (Requests) Requests.Add(target); return; }
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }
}
