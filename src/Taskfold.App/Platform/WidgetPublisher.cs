using System;
using System.IO;
using System.Linq;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>Reads the open workspace into <see cref="WidgetInputs"/>; the same reading feeds the published snapshot and the off-screen preview.</summary>
public static class WidgetData
{
    public static WidgetInputs Read(AppHost host, DateTimeOffset now)
    {
        var snapshot = host.Snapshot;
        var source = new ListSource
        {
            Tasks = snapshot.RowsOf("tasks").ToList(), Projects = snapshot.RowsOf("projects").ToList(), Sections = snapshot.RowsOf("sections").ToList(),
            Labels = snapshot.RowsOf("labels").ToList(), SavedViews = snapshot.RowsOf("saved_views").ToList(), ViewOrders = snapshot.RowsOf("view_orders").ToList(),
            UserId = host.UserId,
        };
        return new WidgetInputs
        {
            Source = source, Today = host.Today, Zone = host.Zone, Now = now, Focus = Views.Daily.FocusService.Instance.Active,
            CapacityToday = Capacity(host, source, now), HideTitles = host.Settings.Bool(WidgetCatalog.HideTitlesSetting, false),
        };
    }

    static WidgetCapacityInput? Capacity(AppHost host, ListSource source, DateTimeOffset now)
    {
        try
        {
            if (RitualData.Hours is not { } hours) return null;
            var totals = DayPlan.Totals(source.Tasks, RitualData.Events, host.Today, hours, host.Zone);
            var today = Wire.Day(host.Today);
            var overdue = source.Tasks.Count(t => Row.MayComplete(t) && !Row.Completed(t) && CivilDay.PlannedDay(t, host.ZoneId) is { Length: > 0 } d && string.CompareOrdinal(d, today) < 0);
            return new WidgetCapacityInput(totals.WorkingMinutes, totals.BusyMinutes, totals.EstimatedMinutes, totals.UnestimatedCount, overdue, CalendarServices.Hub.AnyConnected);
        }
        catch (Exception ex) when (ex is PlannerFailure or InvalidOperationException) { return null; }
    }
}

/// <summary>
/// Keeps <c>%LOCALAPPDATA%\Taskfold\Widgets\snapshot.json</c> current: every card of the twelve widgets, rewritten (at most every couple of
/// seconds, and only when the content changed) when tasks, the account, a focus session or the settings change, and every ten minutes so a
/// new day shows. The widget provider reads that file; it never opens the store, so the widgets keep working while the app is closed.
/// Signed out, it publishes the empty snapshot, which makes every widget ask to open Taskfold. Only the real app runs this.
/// </summary>
public sealed class WidgetPublisher : IDisposable
{
    readonly AppHost _host;
    readonly string _path;
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(10) };
    string _written = "";

    public WidgetPublisher(AppHost host)
    {
        _host = host;
        _path = PathFor(host.Paths);
        _debounce.Tick += (_, _) => { _debounce.Stop(); Publish(); };
        _clock.Tick += (_, _) => Publish();
        host.DataChanged += Queue;
        host.AccountChanged += Queue;
        host.Settings.Changed += OnSetting;
        Views.Daily.FocusService.Instance.Changed += Queue;
    }

    /// <summary>Where the snapshot lives for a data root.</summary>
    public static string PathFor(AppPaths paths) => Path.Combine(paths.Root, WidgetCatalog.SnapshotFolder, WidgetCatalog.SnapshotFile);

    void Queue() { if (!_debounce.IsEnabled) _debounce.Start(); }
    void OnSetting(string key) { if (key == WidgetCatalog.HideTitlesSetting) Dispatcher.UIThread.Post(Queue); }

    /// <summary>Publishes now and keeps publishing.</summary>
    public void Start() { Publish(); _clock.Start(); }

    /// <summary>Writes the snapshot if it differs from the last one written. False when nothing was written.</summary>
    public bool Publish()
    {
        try
        {
            var snapshot = _host.Mode == AccountMode.SignedOut ? WidgetSnapshot.Empty : WidgetCardBuilder.Snapshot(WidgetData.Read(_host, DateTimeOffset.Now));
            var json = snapshot.ToJson();
            // The time of the snapshot changes every write; compare what the widgets would show.
            var key = (snapshot with { UpdatedAt = null }).ToJson();
            if (key == _written) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json, new System.Text.UTF8Encoding(false));
            File.Move(temp, _path, true);
            _written = key;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine("Widget snapshot not written: " + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        _debounce.Stop(); _clock.Stop();
        _host.DataChanged -= Queue; _host.AccountChanged -= Queue; _host.Settings.Changed -= OnSetting;
        Views.Daily.FocusService.Instance.Changed -= Queue;
    }
}
