using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// The focus timer and the Pomodoro cycle. One instance lives for the whole app, so the timer keeps running while the user
/// moves between sections. The session itself is the account's synced <c>focus_sessions</c> "current" row (the clock is UTC
/// milliseconds, nothing ticks in storage); the Pomodoro cycle, its settings and the tally are device-local and kept in
/// <see cref="AppSettings"/>. Focus time is recorded the way the Mac records it: <see cref="ActualTime.Recording"/> into the
/// task's <c>actual:</c> row of <c>view_orders</c>, together with the session write.
/// </summary>
public sealed class FocusService
{
    public static FocusService Instance { get; } = new();

    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    PomodoroCycle? _cycle;
    PomodoroSettings _settings = new();
    PomodoroMode _mode = PomodoroMode.Single;
    PomodoroTally _tally = new();
    AppHost? _host;
    string _announced = "";

    /// <summary>Raised on the UI thread every second while a session exists, and after every change.</summary>
    public event Action? Changed;

    public PomodoroSettings Settings => _settings;
    public PomodoroMode Mode => _mode;
    public PomodoroCycle? Cycle => _cycle;
    public PomodoroTally Tally => _tally;

    /// <summary>Test seam: replaces the wall clock.</summary>
    internal static Func<DateTimeOffset>? Clock;
    internal static DateTimeOffset Now => Clock?.Invoke() ?? DateTimeOffset.Now;
    internal void TickNow() => Tick();

    AppHost Host => _host ?? AppHost.Current;

    FocusService() => _timer.Tick += (_, _) => Tick();

    /// <summary>Attaches to <see cref="AppHost.Current"/> the first time, and again if the host was replaced.</summary>
    public void EnsureAttached()
    {
        if (AppHost.Current is { } host && !ReferenceEquals(host, _host)) Attach(host);
    }

    /// <summary>Connects to the current host: reads the device-local state and starts the clock. Safe to call again.</summary>
    public void Attach(AppHost host)
    {
        _host = host;
        var s = host.Settings;
        _settings = new PomodoroSettings(s.Int("pomodoro.work", 25), s.Int("pomodoro.short", 5), s.Int("pomodoro.long", 15), s.Int("pomodoro.rounds", 4), s.Bool("pomodoro.auto"));
        _mode = s.String("pomodoro.mode") == "pomodoro" ? PomodoroMode.Pomodoro : PomodoroMode.Single;
        _tally = ReadTally(s.Node("pomodoro.tally"));
        _cycle = ReadCycle(s.Node("pomodoro.cycle"));
        _announced = "";
        if (!_timer.IsEnabled) _timer.Start();
        Reconcile(announce: false);
        Changed?.Invoke();
    }

    // ---- Reading ----

    public FocusSession? Session
    {
        get
        {
            var row = Host.Find("focus_sessions", FocusSessionChange.RecordId);
            return FocusSessionChange.Session(row, Host.UserId);
        }
    }

    /// <summary>A session that has not been ended: running, paused, or run out but not yet dismissed.</summary>
    public FocusSession? Active => Session is { Status: not FocusStatus.Stopped } s ? s : null;

    public bool OnBreak => _cycle is { Phase: not PomodoroPhase.Work };

    /// <summary>True when there is something to show: a live session or a Pomodoro break.</summary>
    public bool IsActive => Active is not null || _cycle is not null;

    public string TitleOf(string taskId) => DailyServices.TaskTitle(Host, taskId) is { Length: > 0 } t ? t : "Task";

    /// <summary>Whole minutes to propose for a task: the Pomodoro work length, else the estimate, else 25.</summary>
    public int SuggestedMinutes(string? taskId)
    {
        if (_mode == PomodoroMode.Pomodoro) return _settings.WorkMinutes;
        if (taskId is not null && Host.Find("tasks", taskId) is { } t && Row.DurationMinutes(t) is { } m) return Math.Clamp(m, 5, 180);
        return 25;
    }

    // ---- Commands ----

    public async Task<bool> StartAsync(string taskId, int minutes, bool pomodoro)
    {
        try
        {
            var now = Now;
            var mutations = new System.Collections.Generic.List<Mutation>();
            var old = Session;
            if (old is { Status: not FocusStatus.Stopped }) AddRecording(mutations, SettledOf(old, now), now);
            var session = FocusSession.Start(taskId, minutes, now);
            mutations.Add(FocusSessionChange.Make(session, Host.Find("focus_sessions", FocusSessionChange.RecordId), Host.UserId));
            _mode = pomodoro ? PomodoroMode.Pomodoro : PomodoroMode.Single;
            Host.Settings.Set("pomodoro.mode", pomodoro ? "pomodoro" : "single");
            _cycle = pomodoro ? PomodoroCycle.Start(session.TaskId, session.Id) : null;
            SaveCycle();
            _announced = "";
            return await Commit(mutations);
        }
        catch (FocusFailure e) { Tell(e.Message); return false; }
    }

    public Task<bool> PauseAsync() => Change(s => s.Paused(Now), record: true);
    public Task<bool> ResumeAsync() => Change(s => s.Resumed(Now), record: false);
    public Task<bool> AddTimeAsync(int minutes) => Change(s => s.Extended(minutes, Now), record: false);

    /// <summary>Ends the session (time so far is recorded) and the Pomodoro cycle.</summary>
    public async Task<bool> FinishAsync()
    {
        _cycle = null; SaveCycle();
        var result = true;
        if (Session is { Status: not FocusStatus.Stopped } s)
            result = await Change(x => x.Stopped(Now), record: true);
        Changed?.Invoke();
        return result;
    }

    /// <summary>Pomodoro: begin the break that is waiting.</summary>
    public void StartBreak() { if (_cycle is null) return; _cycle.StartBreak(_settings, Now); SaveCycle(); Changed?.Invoke(); }
    public void SkipBreak() { if (_cycle is null) return; _cycle.SkipBreak(_settings); SaveCycle(); Changed?.Invoke(); }
    public void PauseBreak() { _cycle?.PauseBreak(Now); SaveCycle(); Changed?.Invoke(); }
    public void ResumeBreak() { _cycle?.ResumeBreak(Now); SaveCycle(); Changed?.Invoke(); }

    /// <summary>Pomodoro: start the next work round as a new focus session on the same task.</summary>
    public async Task<bool> BackToWorkAsync()
    {
        if (_cycle is not { } cycle) return false;
        if (cycle.Phase.IsBreak()) cycle.SkipBreak(_settings);
        var round = cycle.Round;
        var ok = await StartAsync(cycle.TaskId, _settings.WorkMinutes, pomodoro: true);
        if (ok && _cycle is { } next) { next.Round = round; SaveCycle(); }
        return ok;
    }

    public void Configure(PomodoroSettings settings)
    {
        _settings = settings.Clamped();
        var s = Host.Settings;
        s.Set("pomodoro.work", _settings.WorkMinutes); s.Set("pomodoro.short", _settings.ShortBreakMinutes); s.Set("pomodoro.long", _settings.LongBreakMinutes);
        s.Set("pomodoro.rounds", _settings.RoundsBeforeLongBreak); s.Set("pomodoro.auto", _settings.AutoStart);
        Changed?.Invoke();
    }

    public void SetMode(PomodoroMode mode) { _mode = mode; Host.Settings.Set("pomodoro.mode", mode == PomodoroMode.Pomodoro ? "pomodoro" : "single"); Changed?.Invoke(); }

    /// <summary>Preview only: moves a fresh Pomodoro cycle to "break ready" as if the work interval had just ended.</summary>
    internal void PreviewBreakReady() { _cycle?.WorkEnded(_settings, Now); SaveCycle(); Changed?.Invoke(); }

    // ---- Internals ----

    async Task<bool> Change(Func<FocusSession, FocusSession> next, bool record)
    {
        if (Session is not { } session) return false;
        try
        {
            var now = Now;
            var updated = next(session);
            var mutations = new System.Collections.Generic.List<Mutation>();
            if (record) AddRecording(mutations, updated, now);
            mutations.Add(FocusSessionChange.Make(updated, Host.Find("focus_sessions", FocusSessionChange.RecordId), Host.UserId));
            return await Commit(mutations);
        }
        catch (FocusFailure e) { Tell(e.Message); return false; }
    }

    static FocusSession SettledOf(FocusSession s, DateTimeOffset now) => s.Status == FocusStatus.Stopped ? s : s.Stopped(now);

    void AddRecording(System.Collections.Generic.List<Mutation> list, FocusSession session, DateTimeOffset now)
    {
        try { if (ActualTime.Recording(session, now, Host.Rows(ActualTime.Table), Host.UserId) is { } m) list.Add(m); }
        catch (InvalidOperationException) { /* another workspace's row: never interrupt focus */ }
    }

    async Task<bool> Commit(System.Collections.Generic.List<Mutation> mutations)
    {
        var ok = await Host.CommitAsync(mutations);
        Changed?.Invoke();
        return ok;
    }

    static void Tell(string text) => Shell.Toast?.Invoke(text);

    void Tick()
    {
        if (!IsActive) return;
        Reconcile(announce: true);
        Changed?.Invoke();
    }

    void Reconcile(bool announce)
    {
        var now = Now;
        var session = Session;
        if (_cycle is not null)
        {
            var outcome = PomodoroCycle.Reconcile(_cycle, session, _settings, now);
            if (outcome.Completed is { } done)
            {
                if (_tally.Record(done.SessionId, done.TaskId, Wire.Day(Host.Today))) { _tally.Prune(); Host.Settings.Set("pomodoro.tally", WriteTally(_tally)); }
                _ = RecordFinished(session, now);
                if (announce) Tell($"Work round done: {TitleOf(done.TaskId)}. Time for a break.");
            }
            _cycle = outcome.Cycle;
            SaveCycle();
            return;
        }
        if (session is { Status: FocusStatus.Running } s && s.Finished(now) && _announced != s.Id)
        {
            _announced = s.Id;
            _ = RecordFinished(s, now);
            if (announce) Tell($"Focus finished: {TitleOf(s.TaskId)}");
        }
    }

    async Task RecordFinished(FocusSession? session, DateTimeOffset now)
    {
        if (session is null) return;
        var list = new System.Collections.Generic.List<Mutation>();
        AddRecording(list, session, now);
        if (list.Count > 0) await Host.CommitAsync(list);
    }

    // ---- Device-local persistence ----

    void SaveCycle()
    {
        if (_host is null) return;
        if (_cycle is null) { _host.Settings.Remove("pomodoro.cycle"); return; }
        _host.Settings.Set("pomodoro.cycle", WriteCycle(_cycle));
    }

    static JsonObject WriteCycle(PomodoroCycle c) => new()
    {
        ["task"] = c.TaskId, ["round"] = c.Round, ["phase"] = (int)c.Phase, ["stage"] = (int)c.Stage, ["session"] = c.SessionId,
        ["clock"] = c.Clock is { } k ? new JsonObject { ["duration"] = k.DurationSeconds, ["elapsed"] = k.ElapsedMilliseconds, ["started"] = k.StartedAt, ["changed"] = k.ChangedAt, ["running"] = k.RunningSince } : null,
    };

    static PomodoroCycle? ReadCycle(JsonNode? node)
    {
        if (node is not JsonObject o || o.StrOr("task").Length == 0) return null;
        PomodoroClock? clock = null;
        if (o.Obj("clock") is { } k)
            clock = new PomodoroClock { DurationSeconds = k.Int("duration"), ElapsedMilliseconds = k.Long("elapsed") ?? 0, StartedAt = k.Long("started") ?? 0, ChangedAt = k.Long("changed") ?? 0, RunningSince = k.Long("running") };
        return new PomodoroCycle { TaskId = o.StrOr("task"), Round = Math.Max(1, o.Int("round", 1)), Phase = (PomodoroPhase)Math.Clamp(o.Int("phase"), 0, 2), Stage = (PomodoroStage)Math.Clamp(o.Int("stage"), 0, 2), SessionId = o.Str("session"), Clock = clock };
    }

    static JsonObject WriteTally(PomodoroTally t)
    {
        var days = new JsonObject();
        foreach (var (day, tasks) in t.Days) { var d = new JsonObject(); foreach (var (task, n) in tasks) d[task] = n; days[day] = d; }
        return new JsonObject { ["days"] = days, ["counted"] = Rec.ArrayOf(t.Counted) };
    }

    static PomodoroTally ReadTally(JsonNode? node)
    {
        var t = new PomodoroTally();
        if (node is not JsonObject o) return t;
        if (o.Obj("days") is { } days)
            foreach (var (day, value) in days)
                if (value is JsonObject tasks) t.Days[day] = tasks.ToDictionary(p => p.Key, p => (int)(Row.NumberOf(p.Value) ?? 0));
        t.Counted = o.Strings("counted");
        return t;
    }
}
