using System;
using System.Threading.Tasks;

namespace Taskfold.App.Platform;

/// <summary>Runs the work of an <c>async void</c> handler so that nothing it throws can escape and end the app: the failure is logged and shown instead.</summary>
public static class UiGuard
{
    /// <summary>The message shown to the user when a handler failed.</summary>
    public const string FailedText = "That did not work. Nothing was lost; try again.";

    /// <param name="work">What the handler does.</param>
    /// <param name="source">Names the handler in the crash log.</param>
    /// <param name="report">Shows the user a message (the strip or toast of the surface); optional.</param>
    public static async Task Run(Func<Task> work, string source, Action<string>? report = null)
    {
        try { await work(); }
        catch (Exception ex)
        {
            try { CrashHandler.Record(ex, source, fatal: false); } catch (Exception) { /* logging is best effort */ }
            try { report?.Invoke(FailedText); } catch (Exception) { /* so is telling the user */ }
        }
    }
}
