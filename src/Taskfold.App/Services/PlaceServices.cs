using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>This device's saved places, kept in its settings (never synced, never in a task).</summary>
public static class PlaceStore
{
    /// <summary>Master switch for place reminders on this device.</summary>
    public const string EnabledKey = "taskfold.places.enabled";
    const string FiredKey = "taskfold.places.fired";

    /// <summary>Reads the book, creating this device's id the first time.</summary>
    public static PlaceBook Load(AppSettings settings)
    {
        var book = PlaceBook.FromRaw(settings.Node(PlaceBook.SettingsKey));
        if (!JsonNode.DeepEquals(settings.Node(PlaceBook.SettingsKey), book.ToRaw())) settings.Set(PlaceBook.SettingsKey, book.ToRaw());
        return book;
    }

    /// <summary>Writes the book.</summary>
    public static void Save(AppSettings settings, PlaceBook book) => settings.Set(PlaceBook.SettingsKey, book.ToRaw());

    /// <summary>The account key places and reminders belong to.</summary>
    public static string Account(AppHost host) => host.UserId.Length == 0 ? AppHost.LocalUserId : host.UserId;

    /// <summary>Once-reminders that already fired.</summary>
    public static List<string> LoadFired(AppSettings settings) => (settings.Node(FiredKey) as JsonArray)?.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0).ToList() ?? [];

    /// <summary>Stores the once-reminders that fired.</summary>
    public static void SaveFired(AppSettings settings, IEnumerable<string> fired) => settings.Set(FiredKey, Rec.ArrayOf(fired));
}

/// <summary>
/// Shows place reminders while Taskfold runs. Windows has no geofence for an unpackaged app, so while at least one place reminder is armed the
/// monitor reads the device position once a minute and lets <see cref="PlaceTrigger"/> decide. Nothing is read when nothing is armed, when the
/// switch is off, or when Windows location is off for desktop apps. Reminders cannot fire while Taskfold is not running.
/// </summary>
public sealed class PlaceMonitor : IDisposable
{
    /// <summary>How often the position is read while a reminder is armed.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    readonly AppHost _host;
    readonly INotifier _notifier;
    readonly Func<ILocationSource> _source;
    readonly DispatcherTimer _timer = new() { Interval = Interval };
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(800) };
    PlaceTrigger _trigger = new();
    bool _started, _busy;

    public PlaceMonitor(AppHost host, INotifier notifier, Func<ILocationSource>? source = null)
    {
        _host = host; _notifier = notifier; _source = source ?? (() => LocationSources.Current);
        _timer.Tick += (_, _) => _ = PollAsync();
        _debounce.Tick += (_, _) => { _debounce.Stop(); Resolve(); _ = PollAsync(); };
    }

    /// <summary>Raised after each poll (Settings shows the state).</summary>
    public event Action? Changed;
    /// <summary>The text Settings shows: why nothing is being watched, or when the position was last read.</summary>
    public string Status { get; private set; } = "";
    /// <summary>Reminders that fired in this session (the self test reads it).</summary>
    public int Fired { get; private set; }

    bool Enabled => _host.Settings.Bool(PlaceStore.EnabledKey, true);

    /// <summary>Starts watching.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _trigger = new PlaceTrigger(PlaceStore.LoadFired(_host.Settings));
        _host.DataChanged += OnChanged;
        _host.Settings.Changed += key => { if (key is PlaceBook.SettingsKey or PlaceStore.EnabledKey) Dispatcher.UIThread.Post(OnChanged); };
        _timer.Start();
        OnChanged();
    }

    void OnChanged() { _debounce.Stop(); _debounce.Start(); }

    /// <summary>The place reminders that can fire here now.</summary>
    public List<ArmedPlace> Armed()
        => PlaceReminders.Armed(_host.Rows("tasks"), PlaceStore.Load(_host.Settings), PlaceStore.Account(_host));

    /// <summary>Turns waiting "at Home" requests into reminders when the place is saved on this device.</summary>
    public void Resolve()
    {
        if (_host.Mode == AccountMode.SignedOut) return;
        var book = PlaceStore.Load(_host.Settings);
        if (book.Places.Count == 0) return;
        var account = PlaceStore.Account(_host);
        foreach (var task in _host.Rows("tasks").Where(t => !t.Bool("completed")).ToList())
        {
            if (PlaceReminders.Resolving(task, book, account) is not { } resolved) continue;
            _ = TaskActions.Current.RunAsync([RowEdit.Patch(task, new JsonObject { ["reminder_specs"] = resolved["reminder_specs"]?.DeepClone() })]);
        }
    }

    /// <summary>One check: read the position if something is armed and let the trigger decide.</summary>
    public async Task PollAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (!Enabled) { Status = "Place reminders are off."; return; }
            var armed = Armed();
            if (armed.Count == 0) { Status = "No place reminders are armed on this device."; return; }
            var source = _source();
            var fix = await source.GetAsync();
            if (fix is null)
            {
                Status = await source.RequestAccessAsync() == LocationAccess.Allowed ? "Waiting for a position from Windows." : "Windows location is off for desktop apps. Turn it on in Settings ▸ Privacy & security ▸ Location.";
                return;
            }
            Status = "Position checked " + DateTime.Now.ToString("t") + ".";
            foreach (var fire in _trigger.Observe(fix.Value, armed))
            {
                _notifier.Show(new ToastRequest(ToastKind.Reminder, fire.Reminder.TaskId, fire.Reminder.ReminderId, fire.Reminder.TaskTitle,
                    (fire.Reminder.Transition == PlaceTransition.Arrive ? "Arrived at " : "Left ") + fire.Reminder.Place.Name) { Activation = ToastActivation.Foreground });
                Fired++;
            }
            PlaceStore.SaveFired(_host.Settings, _trigger.Fired);
        }
        catch (Exception e) { Status = "Couldn't read the position: " + e.Message; }
        finally { _busy = false; Changed?.Invoke(); }
    }

    public void Dispose() { _timer.Stop(); _debounce.Stop(); }
}
