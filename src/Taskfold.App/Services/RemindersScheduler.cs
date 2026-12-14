using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Shows task reminders as toasts while the app runs. A timer wakes at the next due time (and after every data change);
/// <see cref="ReminderPlanner"/> says what is due, a persisted ledger makes sure nothing is shown twice, and the toast
/// buttons (Complete, Remind me in …, Move to tomorrow, Open) come back through <see cref="INotifier.Activated"/>.
/// When the app quits it hands the upcoming reminders to Windows so they still appear while Taskfold is closed; on the next
/// start those are reconciled so nothing repeats.
/// </summary>
public sealed class RemindersScheduler : IDisposable
{
    /// <summary>Most toasts shown in one go; a long absence does not bury the user.</summary>
    public const int MaxBurst = 5;
    static readonly TimeSpan MinWait = TimeSpan.FromSeconds(1), MaxWait = TimeSpan.FromSeconds(60);

    readonly AppHost _host;
    readonly INotifier _notifier;
    readonly DispatcherTimer _timer = new();
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(800) };
    ReminderLedger _ledger = new();
    SnoozeQueue _snoozes = new();
    bool _started;

    public RemindersScheduler(AppHost host, INotifier notifier)
    {
        _host = host;
        _notifier = notifier;
        _timer.Tick += (_, _) => Tick();
        _debounce.Tick += (_, _) => { _debounce.Stop(); Tick(); };
    }

    /// <summary>Reminders are on unless the user turned them off (Settings ▸ Reminders).</summary>
    public bool Enabled => _host.Settings.Bool(AppSettings.RemindersEnabled, true);

    /// <summary>Loads the ledger, reconciles toasts Windows handled while the app was closed, and starts watching.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        var settings = _host.Settings;
        _ledger = new ReminderLedger(settings.Node(ReminderLedger.SettingsKey));
        _snoozes = new SnoozeQueue(settings.Node(SnoozeQueue.SettingsKey));
        Reconcile();
        _host.DataChanged += OnDataChanged;
        _host.Settings.Changed += OnSettingChanged;
        _notifier.Activated += OnActivated;
        Tick();
    }

    void OnDataChanged()
    {
        // A focus session starting, pausing or being extended moves its finish toast at once; the rest waits for the quiet moment.
        try { SyncFocusAlert(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Focus alert failed: " + ex.Message); }
        _debounce.Stop(); _debounce.Start();
    }

    void OnSettingChanged(string key)
    {
        if (key is AppSettings.RemindersEnabled) Dispatcher.UIThread.Post(SyncFocusAlert);
        if (key is AppSettings.RemindersEnabled or WeeklyReviewReminder.EnabledKey or WeeklyReviewReminder.WeekdayKey or WeeklyReviewReminder.MinutesKey) Dispatcher.UIThread.Post(Tick);
    }

    void OnActivated(NotificationAction action) => Dispatcher.UIThread.Post(() => Handle(action));

    // ---- Startup and shutdown with Windows-scheduled toasts ----

    void Reconcile()
    {
        var log = new ScheduledToastLog(_host.Settings.Node(ScheduledToastLog.SettingsKey));
        if (log.Items.Count == 0) return;
        var now = DateTimeOffset.Now;
        var (delivered, pending) = log.Resolve(now);
        foreach (var toast in delivered)
        {
            _ledger.MarkSignature(toast.Signature, DateTimeOffset.FromUnixTimeMilliseconds(toast.AtMs));
            if (toast.IsSnooze) _snoozes.RemoveDelivered(toast.Signature, toast.AtMs);
        }
        foreach (var toast in pending) _notifier.Cancel(toast.Tag); // the running app shows these itself
        _host.Settings.Remove(ScheduledToastLog.SettingsKey);
        Save();
    }

    /// <summary>Hands the next reminders to Windows so they appear while the app is closed. Call when quitting.</summary>
    public void ScheduleAhead()
    {
        if (!_started) return;
        _timer.Stop(); _debounce.Stop();
        var weekly = WeeklySettings();
        var weeklyAt = WeeklyReviewReminder.Evaluate(weekly.On, weekly.Weekday, weekly.Minutes, DateTimeOffset.Now, _host.Zone, _ => true).NextAt;
        if (!Enabled || _host.Mode == AccountMode.SignedOut)
        {
            if (weeklyAt is { } only) ScheduleWeekly(only, new ScheduledToastLog());
            return;
        }
        try
        {
            var now = DateTimeOffset.Now;
            var tasks = _host.Rows("tasks");
            var log = new ScheduledToastLog();
            if (weeklyAt is { } at) { _notifier.Schedule(WeeklyRequest(), at); log.Add(new ScheduledToast(WeeklyRequest().Tag, WeeklyReviewReminder.Signature(at), at.ToUnixTimeMilliseconds())); }
            foreach (var reminder in DueReminder.Plan(tasks, now, _host.Zone).Where(r => !_ledger.Has(r)))
            {
                var request = Request(reminder);
                _notifier.Schedule(request, reminder.Date);
                log.Add(new ScheduledToast(request.Tag, reminder.Signature, reminder.Date.ToUnixTimeMilliseconds()));
            }
            foreach (var snooze in _snoozes.Items.Where(s => s.FireAtMs > now.ToUnixTimeMilliseconds()))
            {
                if (DueReminder.Validated(tasks, snooze.TaskId, snooze.SpecId, snooze.Signature, snooze.Original, _host.Zone) is not { } valid) continue;
                var request = Request(valid);
                _notifier.Schedule(request, snooze.FireAt);
                log.Add(new ScheduledToast(request.Tag, snooze.Signature, snooze.FireAtMs, IsSnooze: true));
            }
            _host.Settings.Set(ScheduledToastLog.SettingsKey, log.ToJson());
            Save();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Scheduling reminders failed: " + ex.Message); }
    }

    void ScheduleWeekly(DateTimeOffset at, ScheduledToastLog log)
    {
        try
        {
            _notifier.Schedule(WeeklyRequest(), at);
            log.Add(new ScheduledToast(WeeklyRequest().Tag, WeeklyReviewReminder.Signature(at), at.ToUnixTimeMilliseconds()));
            _host.Settings.Set(ScheduledToastLog.SettingsKey, log.ToJson());
            Save();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Scheduling the weekly review reminder failed: " + ex.Message); }
    }

    // ---- Timer ----

    void Tick()
    {
        _timer.Stop();
        try { Run(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Reminder check failed: " + ex.Message); }
        finally { if (_started) _timer.Start(); }
    }

    void Run()
    {
        var wait = MaxWait;
        SyncFocusAlert();
        var weeklyNext = WeeklyReviewTick();
        if (_host.Mode == AccountMode.SignedOut || !Enabled) { _timer.Interval = weeklyNext is { } w ? Clamp(w - DateTimeOffset.Now) : wait; return; }
        var now = DateTimeOffset.Now;
        var tasks = _host.Rows("tasks");
        var changed = false;

        var decision = ReminderPlanner.Evaluate(tasks, _host.Zone, now, _ledger);
        // Newest first, so a long absence shows the reminders that still matter; the older ones are recorded as shown.
        var show = decision.Fire.OrderByDescending(r => r.Date).Take(MaxBurst).Reverse().ToList();
        foreach (var reminder in decision.Fire)
        {
            _ledger.Mark(reminder, now);
            changed = true;
        }
        foreach (var reminder in show) _notifier.Show(Request(reminder));

        foreach (var snooze in _snoozes.Due(now))
        {
            _snoozes.Remove(snooze);
            changed = true;
            if (DueReminder.Validated(tasks, snooze.TaskId, snooze.SpecId, snooze.Signature, snooze.Original, _host.Zone) is { } valid)
                _notifier.Show(Request(valid));
        }

        if (_ledger.Prune(now)) changed = true;
        if (changed) Save();

        var next = new[] { decision.NextAt, _snoozes.Next(now), weeklyNext }.Where(d => d is not null).Select(d => d!.Value).DefaultIfEmpty().Min();
        if (next != default) wait = Clamp(next - now);
        _timer.Interval = wait;
    }

    // ---- Focus finished ----

    string _focusTag = "", _focusSignature = "";
    DateTimeOffset _focusDate;

    /// <summary>
    /// The "Time well spent" toast for a running focus session (the Mac's FocusFinish alert, built in Core): scheduled with Windows for the
    /// moment the timer ends, so it also appears while Taskfold is minimised or closed, and withdrawn or replaced when the session is
    /// paused, extended, finished early or switched to another task. Follows Settings ▸ Reminders ▸ Task reminders.
    /// </summary>
    /// <summary>Withdraws a task's reminder toasts; the focus-finished toast shares the task's group, so it is scheduled again when it was among them.</summary>
    internal void CancelTaskKeepingFocus(string taskId)
    {
        _notifier.CancelTask(taskId);
        _focusTag = ""; _focusSignature = "";
        SyncFocusAlert();
    }

    void SyncFocusAlert()
    {
        FocusFinishEvent? alert = null;
        if (Enabled && _host.Mode != AccountMode.SignedOut)
            alert = FocusFinish.Event(_host.Find(FocusSessionChange.Table, FocusSessionChange.RecordId), _host.Rows("tasks"), _host.UserId);
        var now = DateTimeOffset.Now;
        // Once it has gone off (or was delivered while the app was closed) it is Windows' to show and clear: never cancel a delivered toast.
        var gone = alert is not null && alert.Date <= now;
        if (gone) alert = null;
        var signature = alert?.Signature ?? "";
        if (signature == _focusSignature) return;
        if (_focusTag.Length > 0 && _focusDate > now) _notifier.Cancel(_focusTag);
        _focusTag = ""; _focusSignature = signature;
        if (alert is null) return;
        var request = new ToastRequest(ToastKind.FocusFinished, alert.TaskId, alert.SessionId, alert.Title, alert.Body);
        _notifier.Schedule(request, alert.Date);
        _focusTag = request.Tag; _focusDate = alert.Date;
    }

    // ---- Weekly review reminder ----

    (bool On, int Weekday, int Minutes) WeeklySettings()
    {
        var s = _host.Settings;
        return (s.Bool(WeeklyReviewReminder.EnabledKey), s.Int(WeeklyReviewReminder.WeekdayKey, WeeklyReview.DefaultReminderWeekday), s.Int(WeeklyReviewReminder.MinutesKey, WeeklyReview.DefaultReminderMinutes));
    }

    /// <summary>Shows the weekly review reminder when its time has just passed (once per occurrence) and returns the next time to look.</summary>
    DateTimeOffset? WeeklyReviewTick()
    {
        var (on, weekday, minutes) = WeeklySettings();
        var now = DateTimeOffset.Now;
        var decision = WeeklyReviewReminder.Evaluate(on, weekday, minutes, now, _host.Zone, _ledger.HasSignature);
        if (decision.Fire is { } fire)
        {
            _ledger.MarkSignature(WeeklyReviewReminder.Signature(fire), now);
            _notifier.Show(WeeklyRequest());
            Save();
        }
        else if (!on) _notifier.Cancel(WeeklyRequest().Tag);
        return decision.NextAt;
    }

    static ToastRequest WeeklyRequest()
        => new(ToastKind.WeeklyReview, WeeklyReview.ReminderIdentifier, null, WeeklyReviewReminder.Title, WeeklyReviewReminder.Body);

    static TimeSpan Clamp(TimeSpan span) => span < MinWait ? MinWait : span > MaxWait ? MaxWait : span;

    void Save()
    {
        _host.Settings.Set(ReminderLedger.SettingsKey, _ledger.ToJson());
        _host.Settings.Set(SnoozeQueue.SettingsKey, _snoozes.ToJson());
    }

    // ---- Toasts ----

    /// <summary>The delay the "Remind me in …" button offers: the account's snooze preference, one hour by default.</summary>
    public int SnoozeMinutes()
    {
        var row = ReminderSnooze.RowFor(_host.Rows(ReminderSnooze.Table), _host.UserId);
        return ReminderSnooze.Minutes(row?.Obj("settings")) ?? 60;
    }

    ToastRequest Request(DueReminder reminder)
    {
        var title = string.IsNullOrWhiteSpace(reminder.Title) ? "Task reminder" : reminder.Title.Trim();
        var body = reminder.Body.Trim();
        if (body.Length > 160) body = body[..157].TrimEnd() + "…";
        return new ToastRequest(ToastKind.Reminder, reminder.TaskId, ReminderToken.Encode(reminder), title, body.Length == 0 ? null : body)
        {
            SnoozeMinutes = SnoozeMinutes(),
        };
    }

    // ---- Toast buttons ----

    /// <summary>Carries out a toast button or body click (also used for <c>taskfold://notify</c> links).</summary>
    public void Handle(NotificationAction action)
    {
        if (action.Kind == NotificationActionKind.OpenWeeklyReview) { AppLifecycle.ShowMainWindow(); Shell.Run("plan.weekly"); return; }
        var taskId = action.TaskId;
        if (string.IsNullOrEmpty(taskId)) return;
        switch (action.Kind)
        {
            case NotificationActionKind.Open:
            case NotificationActionKind.OpenFocus:
                if (_host.Find("tasks", taskId) is null) return;
                AppLifecycle.ShowMainWindow();
                Shell.OpenTask?.Invoke(taskId);
                break;
            case NotificationActionKind.Complete:
                if (Validate(action) is null || _host.Find("tasks", taskId) is not { } task || Row.Completed(task)) return;
                _ = TaskActions.Current.ToggleAsync(task);
                CancelTaskKeepingFocus(taskId);
                break;
            case NotificationActionKind.Snooze:
                if (Validate(action) is not { } reminder || action.Minutes is not { } minutes) return;
                if (_snoozes.Add(reminder, minutes, DateTimeOffset.Now) is null) return;
                CancelTaskKeepingFocus(taskId);
                Save();
                Tick();
                break;
            case NotificationActionKind.MoveToTomorrow:
                if (Validate(action) is null || _host.Find("tasks", taskId) is not { } moving || Row.Completed(moving)) return;
                _ = TaskActions.Current.ScheduleAsync([moving], _host.Today.AddDays(1));
                CancelTaskKeepingFocus(taskId);
                break;
        }
    }

    /// <summary>The reminder a toast button belongs to, re-checked against the task as it is now; null when it no longer applies.</summary>
    DueReminder? Validate(NotificationAction action)
    {
        if (action.TaskId is not { Length: > 0 } taskId || !ReminderToken.TryParse(action.ReminderId, out var spec, out var signature, out var original)) return null;
        return DueReminder.Validated(_host.Rows("tasks"), taskId, spec, signature, original, _host.Zone);
    }

    public void Dispose()
    {
        _timer.Stop(); _debounce.Stop();
        _host.DataChanged -= OnDataChanged;
        _host.Settings.Changed -= OnSettingChanged;
        _notifier.Activated -= OnActivated;
        _started = false;
    }
}
