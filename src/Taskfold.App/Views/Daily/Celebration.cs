using System;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// Completion craft moments. Watches Today's ring after every completion (and every data change, so it does not matter how
/// a task was completed); when the last open task of the day is done, the ring closes: a small pulse on the ring, the
/// two-note cue if sounds are on, and the "Day done" line. A streak or level-up toast follows two seconds later.
/// Decisions and words come from <see cref="CraftMoments"/> and <see cref="MomentumCelebration"/>.
/// </summary>
public static class Celebration
{
    static TaskActions? _actions;
    static CraftRing? _previous;
    static string? _previousDay;
    static bool _pulse;
    static SoundPlayer? _sound;

    /// <summary>Raised when the ring just closed.</summary>
    public static event Action? RingClosed;

    /// <summary>True once after a close, so a header built a moment later can still play it.</summary>
    public static bool ConsumePulse() { var v = _pulse; _pulse = false; return v; }

    /// <summary>Starts watching. Safe to call repeatedly; follows a replaced <see cref="TaskActions.Current"/>.</summary>
    public static void Start()
    {
        var host = AppHost.Current;
        if (host is null) return;
        if (TaskActions.Current is { } actions && !ReferenceEquals(actions, _actions))
        {
            if (_actions is not null) _actions.Completed -= OnCompleted;
            _actions = actions;
            actions.Completed += OnCompleted;
            host.DataChanged -= OnData; host.DataChanged += OnData;
            _previous = Current(host); _previousDay = Wire.Day(host.Today);
        }
    }

    static CraftRing Current(AppHost host)
    {
        var ring = DailyServices.Ring(host);
        return new CraftRing(ring.PlannedMinutes, ring.DoneMinutes, ring.TaskCount, ring.DoneCount);
    }

    static void OnData() => Observe(false);
    static void OnCompleted() => Observe(true);

    /// <summary>Compares today's ring with the last one seen and fires the moments. Idempotent.</summary>
    public static void Observe(bool afterCompletion, bool appActive = true)
    {
        var host = AppHost.Current;
        var today = Wire.Day(host.Today);
        var current = Current(host);
        var before = _previous; var beforeDay = _previousDay;
        _previous = current; _previousDay = today;
        var key = CraftMoments.RingCloseKey(host.UserId);
        var close = CraftMoments.RingClose(before, beforeDay, current, today, host.Settings.String(key).Length == 0 ? null : host.Settings.String(key),
            host.Settings.Bool(AppSettings.PlayCompletionSound, true), appActive);
        MomentumMilestone? milestone = null;
        if (afterCompletion) milestone = Milestone(host);
        if (close is not null && CraftMoments.DayDone(current) is { } done)
        {
            host.Settings.Set(key, today);
            _pulse = true;
            RingClosed?.Invoke();
            if (close.Sound) (_sound ??= new SoundPlayer()).Play(SoundEffect.CompleteRing);
            Shell.Toast?.Invoke(done.Text);
            if (milestone is not null) Later(close.GoalToastDelay, milestone);
        }
        else if (milestone is not null) Tell(milestone);
    }

    static MomentumMilestone? Milestone(AppHost host)
    {
        try
        {
            var goals = DailyServices.Goals(host);
            var now = DateTimeOffset.Now;
            var reading = InsightsReading.Build(host.Rows("tasks"), goals, now);
            var summary = Momentum.Summary(reading.Momentum, goals, now);
            return MomentumCelebration.Milestone(summary, goals, reading.Today, host.UserId, now, new SettingsStore(host.Settings));
        }
        catch (Exception) { return null; }
    }

    static void Later(double seconds, MomentumMilestone m) => DispatcherTimer.RunOnce(() => Tell(m), TimeSpan.FromSeconds(seconds));
    static void Tell(MomentumMilestone m) => Shell.Toast?.Invoke(m.Short + ". " + m.Detail);

    sealed class SettingsStore(AppSettings settings) : IMomentumStore
    {
        public int? GetInt(string key) => settings.Has(key) ? settings.Int(key) : null;
        public void SetInt(string key, int value) => settings.Set(key, value);
        public string? GetString(string key) => settings.Has(key) ? settings.String(key) : null;
        public void SetString(string key, string value) => settings.Set(key, value);
    }
}
