namespace Taskfold.Core;

/// <summary>Single Focus session or the Pomodoro rhythm (device-local preference).</summary>
public enum PomodoroMode { Single, Pomodoro }

/// <summary>Where the Pomodoro cycle is: a work round or a break.</summary>
public enum PomodoroPhase { Work, ShortBreak, LongBreak }

/// <summary>Where the cycle waits: running, paused, or ready (the interval ended and the person decides).</summary>
public enum PomodoroStage { Running, Paused, Ready }

/// <summary>Helpers for <see cref="PomodoroPhase"/>.</summary>
public static class PomodoroPhases
{
    /// <summary>True for short and long breaks.</summary>
    public static bool IsBreak(this PomodoroPhase p) => p != PomodoroPhase.Work;
    /// <summary>"Work", "Break" or "Long break".</summary>
    public static string Title(this PomodoroPhase p) => p switch { PomodoroPhase.Work => "Work", PomodoroPhase.ShortBreak => "Break", _ => "Long break" };
}

/// <summary>
/// Per-device Pomodoro settings; every value is clamped. The synced Focus session row is untouched: each work
/// interval is an ordinary Focus session, and breaks and the cycle stay local (persistence is a seam).
/// </summary>
public sealed record PomodoroSettings
{
    /// <summary>1..180.</summary>
    public const int WorkMin = 1, WorkMax = 180;
    /// <summary>1..60.</summary>
    public const int ShortMin = 1, ShortMax = 60;
    /// <summary>1..120.</summary>
    public const int LongMin = 1, LongMax = 120;
    /// <summary>2..8.</summary>
    public const int RoundsMin = 2, RoundsMax = 8;

    /// <summary>Work length in minutes.</summary>
    public int WorkMinutes { get; init; } = 25;
    /// <summary>Short break length.</summary>
    public int ShortBreakMinutes { get; init; } = 5;
    /// <summary>Long break length.</summary>
    public int LongBreakMinutes { get; init; } = 15;
    /// <summary>Work rounds before a long break.</summary>
    public int RoundsBeforeLongBreak { get; init; } = 4;
    /// <summary>Off by default: a break or next round starts only when asked.</summary>
    public bool AutoStart { get; init; }

    /// <summary>The classic rhythm.</summary>
    public PomodoroSettings() { }

    /// <summary>Settings clamped into their ranges.</summary>
    public PomodoroSettings(int work, int shortBreak, int longBreak, int rounds, bool autoStart = false)
    {
        WorkMinutes = Math.Clamp(work, WorkMin, WorkMax); ShortBreakMinutes = Math.Clamp(shortBreak, ShortMin, ShortMax);
        LongBreakMinutes = Math.Clamp(longBreak, LongMin, LongMax); RoundsBeforeLongBreak = Math.Clamp(rounds, RoundsMin, RoundsMax); AutoStart = autoStart;
    }

    /// <summary>This value forced into range.</summary>
    public PomodoroSettings Clamped() => new(WorkMinutes, ShortBreakMinutes, LongBreakMinutes, RoundsBeforeLongBreak, AutoStart);

    /// <summary>Minutes for a phase.</summary>
    public int Minutes(PomodoroPhase phase) => phase switch { PomodoroPhase.Work => WorkMinutes, PomodoroPhase.ShortBreak => ShortBreakMinutes, _ => LongBreakMinutes };
}

/// <summary>A break's clock on UTC milliseconds, like <see cref="FocusSession"/>; a clock that moves back never produces negative progress.</summary>
public sealed record PomodoroClock
{
    /// <summary>Planned length.</summary>
    public int DurationSeconds { get; init; }
    /// <summary>Time spent before the current stretch.</summary>
    public long ElapsedMilliseconds { get; init; }
    /// <summary>UTC ms started.</summary>
    public long StartedAt { get; init; }
    /// <summary>UTC ms last changed.</summary>
    public long ChangedAt { get; init; }
    /// <summary>UTC ms the running stretch began; null when paused.</summary>
    public long? RunningSince { get; init; }

    /// <summary>A running clock.</summary>
    public PomodoroClock() { }

    /// <summary>A new running clock of <paramref name="minutes"/> (at least 1).</summary>
    public PomodoroClock(int minutes, DateTimeOffset now)
    {
        DurationSeconds = Math.Max(1, minutes) * 60;
        var t = FeatureSupport.Milliseconds(now) ?? 0;
        StartedAt = t; ChangedAt = t; RunningSince = t;
    }

    /// <summary>True while running.</summary>
    public bool IsRunning => RunningSince is not null;

    /// <summary>Elapsed ms at <paramref name="now"/>.</summary>
    public long Elapsed(DateTimeOffset now)
    {
        var limit = DurationSeconds * 1000L;
        if (RunningSince is not { } run || FeatureSupport.Milliseconds(now) is not { } t) return Math.Min(limit, ElapsedMilliseconds);
        return Math.Min(limit, ElapsedMilliseconds + Math.Max(0, t - run));
    }

    /// <summary>Seconds left.</summary>
    public double Remaining(DateTimeOffset now) => (DurationSeconds * 1000L - Elapsed(now)) / 1000.0;
    /// <summary>True when no time remains.</summary>
    public bool Finished(DateTimeOffset now) => Remaining(now) <= 0;
    /// <summary>When a running clock ends.</summary>
    public DateTimeOffset? EndDate => RunningSince is { } run ? FeatureSupport.FromMilliseconds(run + DurationSeconds * 1000L - ElapsedMilliseconds) : null;

    /// <summary>The paused clock (this when already paused).</summary>
    public PomodoroClock Paused(DateTimeOffset now)
    {
        if (!IsRunning) return this;
        return this with { ElapsedMilliseconds = Elapsed(now), ChangedAt = Math.Max(ChangedAt, FeatureSupport.Milliseconds(now) ?? ChangedAt), RunningSince = null };
    }

    /// <summary>The resumed clock (this when running or finished).</summary>
    public PomodoroClock Resumed(DateTimeOffset now)
    {
        if (IsRunning || Finished(now)) return this;
        var changed = Math.Max(ChangedAt, FeatureSupport.Milliseconds(now) ?? ChangedAt);
        return this with { ChangedAt = changed, RunningSince = changed };
    }
}

/// <summary>The result of <see cref="PomodoroCycle.Reconcile"/>.</summary>
public sealed record PomodoroOutcome(PomodoroCycle? Cycle, PomodoroCompleted? Completed);

/// <summary>A work interval that finished: count one round for this session.</summary>
public sealed record PomodoroCompleted(string SessionId, string TaskId, DateTimeOffset End);

/// <summary>The cycle of one task: work, break, work... with a long break after N work rounds. Mutating methods change this instance.</summary>
public sealed record PomodoroCycle
{
    /// <summary>Lowercase task id.</summary>
    public string TaskId { get; set; } = "";
    /// <summary>The work round this phase belongs to (1..rounds); a break belongs to the round it follows.</summary>
    public int Round { get; set; }
    /// <summary>Current phase.</summary>
    public PomodoroPhase Phase { get; set; }
    /// <summary>Current stage.</summary>
    public PomodoroStage Stage { get; set; }
    /// <summary>The Focus session of the current or most recent work round.</summary>
    public string? SessionId { get; set; }
    /// <summary>Only breaks have a local clock.</summary>
    public PomodoroClock? Clock { get; set; }

    /// <summary>A fresh cycle at work round 1, running.</summary>
    public static PomodoroCycle Start(string taskId, string sessionId)
        => new() { TaskId = taskId.ToLowerInvariant(), Round = 1, Phase = PomodoroPhase.Work, Stage = PomodoroStage.Running, SessionId = sessionId.ToLowerInvariant() };

    /// <summary>"2 of 4".</summary>
    public string RoundText(int rounds) => $"{Round} of {rounds}";
    /// <summary>"Work · 2 of 4", "Break", "Long break".</summary>
    public string Label(int rounds) => Phase == PomodoroPhase.Work ? "Work · " + RoundText(rounds) : Phase.Title();

    /// <summary>"Focus, work round 2 of 4, 14 minutes left".</summary>
    public string Spoken(int rounds, double? remaining)
    {
        var text = Phase == PomodoroPhase.Work ? $"Focus, work round {Round} of {rounds}" : "Focus, " + Phase.Title().ToLowerInvariant();
        if (remaining is { } r)
        {
            var minutes = Math.Max(0, (int)Math.Ceiling(r / 60));
            text += ", " + (minutes == 1 ? "1 minute left" : $"{minutes} minutes left");
        }
        return text;
    }

    PomodoroPhase NextBreak(PomodoroSettings s) => Round >= s.RoundsBeforeLongBreak ? PomodoroPhase.LongBreak : PomodoroPhase.ShortBreak;

    /// <summary>The work interval finished. True exactly once per interval (the caller counts the round then). With auto-start the break begins at <paramref name="end"/>.</summary>
    public bool WorkEnded(PomodoroSettings settings, DateTimeOffset end)
    {
        if (Phase != PomodoroPhase.Work || Stage == PomodoroStage.Ready) return false;
        Phase = NextBreak(settings); Stage = PomodoroStage.Ready; Clock = null;
        if (settings.AutoStart) StartBreak(settings, end);
        return true;
    }

    /// <summary>"Start break".</summary>
    public void StartBreak(PomodoroSettings settings, DateTimeOffset now)
    {
        if (!Phase.IsBreak() || Stage != PomodoroStage.Ready) return;
        Clock = new PomodoroClock(settings.Minutes(Phase), now); Stage = PomodoroStage.Running;
    }

    /// <summary>"Skip": leave a break for the next work round, which waits to be started.</summary>
    public void SkipBreak(PomodoroSettings settings)
    {
        if (!Phase.IsBreak()) return;
        Round = Phase == PomodoroPhase.LongBreak || Round >= settings.RoundsBeforeLongBreak ? 1 : Round + 1;
        Phase = PomodoroPhase.Work; Stage = PomodoroStage.Ready; Clock = null;
    }

    /// <summary>A running break whose clock ran out moves on, once. True when it did.</summary>
    public bool BreakEnded(PomodoroSettings settings, DateTimeOffset now)
    {
        if (!Phase.IsBreak() || Stage != PomodoroStage.Running || Clock is not { } c || !c.Finished(now)) return false;
        SkipBreak(settings); return true;
    }

    /// <summary>Pauses a running break.</summary>
    public void PauseBreak(DateTimeOffset now)
    {
        if (!Phase.IsBreak() || Stage != PomodoroStage.Running || Clock is not { } c) return;
        Clock = c.Paused(now); Stage = PomodoroStage.Paused;
    }

    /// <summary>Resumes a paused break.</summary>
    public void ResumeBreak(DateTimeOffset now)
    {
        if (!Phase.IsBreak() || Stage != PomodoroStage.Paused || Clock is not { } c) return;
        Clock = c.Resumed(now); Stage = PomodoroStage.Running;
    }

    /// <summary>"Back to work": the new work round starts as this Focus session.</summary>
    public void BeginWork(string sessionId)
    {
        if (Phase != PomodoroPhase.Work || Stage != PomodoroStage.Ready) return;
        SessionId = sessionId.ToLowerInvariant(); Stage = PomodoroStage.Running;
    }

    /// <summary>
    /// Brings the cycle in line with the synced session and the clock (launch, every tick, after every sync). Idempotent.
    /// An interval that ended while closed is counted once and the break begins; a session ended early, replaced or removed ends the cycle uncounted.
    /// </summary>
    public static PomodoroOutcome Reconcile(PomodoroCycle? input, FocusSession? session, PomodoroSettings settings, DateTimeOffset now)
    {
        if (input is null) return new(null, null);
        var cycle = input with { Clock = input.Clock };
        PomodoroCompleted? completed = null;
        for (var i = 0; i < 4; i++)
        {
            if (cycle.Phase == PomodoroPhase.Work)
            {
                if (cycle.Stage == PomodoroStage.Ready) return new(cycle, completed);
                if (session is null || session.Id != cycle.SessionId || session.TaskId != cycle.TaskId) return new(null, completed);
                if (session.Finished(now))
                {
                    var end = session.EndDate ?? FeatureSupport.FromMilliseconds(session.ChangedAt);
                    if (cycle.WorkEnded(settings, end)) completed = new PomodoroCompleted(session.Id, session.TaskId, end);
                    continue;
                }
                if (session.Status == FocusStatus.Stopped) return new(null, completed);
                cycle.Stage = session.Status == FocusStatus.Paused ? PomodoroStage.Paused : PomodoroStage.Running;
                return new(cycle, completed);
            }
            // Another session started elsewhere ends this cycle; the one that just finished is expected.
            if (session is { Status: FocusStatus.Running } s && s.Id != cycle.SessionId && !s.Finished(now)) return new(null, completed);
            if (cycle.BreakEnded(settings, now)) continue;
            return new(cycle, completed);
        }
        return new(cycle, completed);
    }
}

/// <summary>Completed work rounds per task and day (device-local); a round is counted once per Focus session.</summary>
public sealed class PomodoroTally
{
    /// <summary>Days kept by <see cref="Prune"/>.</summary>
    public const int KeepDays = 60;
    /// <summary>Recent session ids remembered.</summary>
    public const int KeepSessions = 64;

    /// <summary>day (yyyy-MM-dd) to task id to rounds.</summary>
    public Dictionary<string, Dictionary<string, int>> Days { get; set; } = new();
    /// <summary>Recently counted session ids.</summary>
    public List<string> Counted { get; set; } = new();

    /// <summary>Counts a round; false when this session was already counted.</summary>
    public bool Record(string sessionId, string taskId, string day)
    {
        var id = sessionId.ToLowerInvariant();
        if (Counted.Contains(id)) return false;
        Counted.Add(id);
        if (Counted.Count > KeepSessions) Counted.RemoveRange(0, Counted.Count - KeepSessions);
        if (!Days.TryGetValue(day, out var tasks)) Days[day] = tasks = new();
        var key = taskId.ToLowerInvariant();
        tasks[key] = tasks.GetValueOrDefault(key) + 1;
        return true;
    }

    /// <summary>Rounds for one task on one day.</summary>
    public int Rounds(string task, string day) => Days.TryGetValue(day, out var t) ? t.GetValueOrDefault(task.ToLowerInvariant()) : 0;
    /// <summary>Rounds on a day across tasks.</summary>
    public int RoundsOn(string day) => Days.TryGetValue(day, out var t) ? t.Values.Sum() : 0;

    /// <summary>Keeps the newest days only.</summary>
    public void Prune()
    {
        var keep = Days.Keys.OrderByDescending(k => k, StringComparer.Ordinal).Take(KeepDays).ToHashSet();
        Days = Days.Where(p => keep.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
    }

    /// <summary>"3 work rounds", for screen readers.</summary>
    public static string Spoken(int count) => count == 1 ? "1 work round" : $"{count} work rounds";
}
