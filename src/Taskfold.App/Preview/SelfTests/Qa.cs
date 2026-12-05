using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Shared plumbing of the self tests: result counting, throwaway workspaces, off-screen windows and input.</summary>
internal static class Qa
{
    public static int Checks, Failures;
    static int _workspaces;
    public static string Area = "";
    public static string Root = Path.Combine(Path.GetTempPath(), "taskfold-selftest-" + Environment.ProcessId);

    public static void Check(bool ok, string what)
    {
        Checks++;
        Console.WriteLine((ok ? "ok   " : "FAIL ") + (Area.Length > 0 ? Area + ": " : "") + what);
        if (!ok) Failures++;
    }

    /// <summary>Runs one group of checks; an exception counts as a failure instead of ending the run.</summary>
    public static void Group(string area, Action body)
    {
        Area = area;
        try { body(); }
        catch (Exception e) { Checks++; Failures++; Console.WriteLine($"FAIL {area}: exception {e.GetType().Name}: {e.Message}\n{Trim(e.StackTrace)}"); }
        finally { CloseDialogs(); }
    }

    static string Trim(string? stack) => string.Join("\n", (stack ?? "").Split('\n').Take(6));

    /// <summary>Check that an action does not throw.</summary>
    public static bool NoThrow(string what, Action action)
    {
        try { action(); Check(true, what); return true; }
        catch (Exception e) { Check(false, what + " threw " + e.GetType().Name + ": " + e.Message + "\n" + Trim(e.StackTrace)); return false; }
    }

    // ---- Workspaces ----

    static string NewDirectory() => Path.Combine(Root, "ws" + ++_workspaces);

    /// <summary>The invented fixture workspace (see <see cref="Fixtures"/>).</summary>
    public static AppHost Filled(Action<AppHost>? extra = null)
    {
        var host = Fixtures.Host(NewDirectory());
        extra?.Invoke(host);
        FeatureRegistry.Register();
        ResetStatics();
        return host;
    }

    /// <summary>A brand-new local workspace with no rows.</summary>
    public static AppHost Empty()
    {
        var dir = NewDirectory();
        Environment.SetEnvironmentVariable("TASKFOLD_DATA_DIR", dir);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var host = AppHost.Create(new AppPaths(dir));
        host.OpenLocal();
        TaskActions.Current = new TaskActions(host);
        FeatureRegistry.Register();
        ResetStatics();
        return host;
    }

    static void ResetStatics()
    {
        Views.Calendar.CalendarSection.Reset();
        Views.Daily.FocusService.Instance.EnsureAttached();
    }

    // ---- Windows and input ----

    public static void Pump(int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Waits (pumping the UI thread) until the condition holds.</summary>
    public static bool Until(Func<bool> done, int milliseconds = 3000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done())
        {
            if (Environment.TickCount64 > end) return false;
            Pump(1);
            System.Threading.Thread.Sleep(5);
        }
        return true;
    }

    public static T Wait<T>(Task<T> task)
    {
        Until(() => task.IsCompleted, 10000);
        return task.IsCompleted ? task.GetAwaiter().GetResult() : throw new TimeoutException("task did not finish");
    }

    public static void Wait(Task task)
    {
        Until(() => task.IsCompleted, 10000);
        if (!task.IsCompleted) throw new TimeoutException("task did not finish");
        task.GetAwaiter().GetResult();
    }

    public static MainWindow Main(AppHost host, string? section = null)
    {
        if (section is not null) host.Settings.Set(AppSettings.Section, section);
        var window = new MainWindow();
        window.Width = 1380; window.Height = 840;
        window.Show();
        Pump(8);
        return window;
    }

    public static Window Show(Control content, double width = 880, double height = 680)
    {
        var window = new Window { Width = width, Height = height, Content = content };
        window.Show();
        Pump();
        return window;
    }

    /// <summary>Closes every dialog the main window opened (and the main window's own children).</summary>
    public static void CloseDialogs()
    {
        for (var pass = 0; pass < 4; pass++)
        {
            var open = new List<Window>();
            if (Shell.Window is { } main) Collect(main, open);
            if (open.Count == 0) break;
            foreach (var w in open) { try { w.Close(); } catch { } }
            Pump();
        }
    }

    static void Collect(Window owner, List<Window> into)
    {
        foreach (var child in owner.OwnedWindows.OfType<Window>().ToList()) { Collect(child, into); into.Add(child); }
    }

    public static List<Window> OpenDialogs() { var l = new List<Window>(); if (Shell.Window is { } w) Collect(w, l); return l; }

    public static void Close(Window? w) { if (w is null) return; try { w.Close(); } catch { } Pump(); }

    // ---- Tree helpers ----

    public static IEnumerable<T> All<T>(Visual root) where T : class => root.GetVisualDescendants().OfType<T>();
    public static T? First<T>(Visual root, Func<T, bool>? where = null) where T : class => All<T>(root).FirstOrDefault(c => where?.Invoke(c) ?? true);
    public static Button? ButtonNamed(Visual root, string text) => All<Button>(root).FirstOrDefault(b => b.IsVisible && FirstText(b) == text);
    /// <summary>The label of a button: its string content, or the first text inside it (icon + title buttons).</summary>
    public static string FirstText(Button b) => b.Content is string s ? s : b.Content is Control c ? (c is TextBlock t ? t.Text : All<TextBlock>(c).Select(x => x.Text).FirstOrDefault(x => !string.IsNullOrEmpty(x))) ?? "" : "";
    public static Button? ButtonStarting(Visual root, string prefix) => All<Button>(root).FirstOrDefault(b => b.IsVisible && FirstText(b).StartsWith(prefix, StringComparison.Ordinal));

    public static string TextOf(Control c) => c switch
    {
        Button b when b.Content is string s => s,
        Button b when b.Content is TextBlock t => t.Text ?? "",
        Button b when b.Content is Control inner => string.Join(" ", All<TextBlock>(inner).Select(t => t.Text)),
        ContentControl cc when cc.Content is string s => s,
        TextBlock t => t.Text ?? "",
        _ => "",
    };

    public static void Click(Button button)
    {
        if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible) { Pump(); return; }
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    public static bool ClickText(Visual root, string text)
    {
        if (ButtonNamed(root, text) is not { } b) return false;
        Click(b); return true;
    }

    public static IEnumerable<string> Texts(Visual root) => All<TextBlock>(root).Where(t => t.IsVisible).Select(t => t.Text ?? "").Where(t => t.Length > 0);
    public static bool HasText(Visual root, string needle) => Texts(root).Any(t => t.Contains(needle, StringComparison.OrdinalIgnoreCase));

    /// <summary>Clicks an item of a button's flyout menu (Move to project, Schedule…).</summary>
    public static bool ClickMenu(Button button, string header)
    {
        if (button.Flyout is not MenuFlyout flyout) return false;
        var item = flyout.Items.OfType<MenuItem>().FirstOrDefault(m => (m.Header as string)?.StartsWith(header, StringComparison.Ordinal) == true);
        if (item is null) return false;
        item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); Pump();
        return true;
    }

    public static void Type(TextBox box, string text) { box.Text = text; Pump(); }

    public static void Press(TopLevel w, Key key, KeyModifiers mods = KeyModifiers.None)
    {
        var raw = RawInputModifiers.None;
        if (mods.HasFlag(KeyModifiers.Control)) raw |= RawInputModifiers.Control;
        if (mods.HasFlag(KeyModifiers.Alt)) raw |= RawInputModifiers.Alt;
        if (mods.HasFlag(KeyModifiers.Shift)) raw |= RawInputModifiers.Shift;
        try
        {
            w.KeyPress(key, raw, PhysicalKey.None, null);
            w.KeyRelease(key, raw, PhysicalKey.None, null);
        }
        catch (ObjectDisposedException) { /* the key closed the window */ }
        Pump();
    }

    public static JsonObject? Task(AppHost host, string title) => host.Rows("tasks").FirstOrDefault(t => t.StrOr("title") == title);
    public static JsonObject? Project(AppHost host, string name) => host.Rows("projects").FirstOrDefault(p => p.StrOr("name") == name);
    public static string Day(AppHost host, int offset = 0) => Wire.Day(host.Today.AddDays(offset));
}
