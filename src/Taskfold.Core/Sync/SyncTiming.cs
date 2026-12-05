namespace Taskfold.Core;

/// <summary>
/// Named timings for keeping devices in step. The REST snapshot stays the source of truth; these only decide when to
/// ask for it. Values mirror the Mac <c>SyncTiming</c>.
/// </summary>
public static class SyncTiming
{
    /// <summary>Realtime events closer together than this share one sync (a bulk edit sends many).</summary>
    public static readonly TimeSpan RealtimeDebounce = TimeSpan.FromMilliseconds(250);
    /// <summary>Safety-net poll while the realtime socket is joined.</summary>
    public static readonly TimeSpan PollIntervalRealtimeJoined = TimeSpan.FromSeconds(600);
    /// <summary>The poll waits in slices of this length and re-reads the interval each time, so a socket that drops mid-wait falls back to the short poll quickly.</summary>
    public static readonly TimeSpan PollWaitSlice = TimeSpan.FromSeconds(30);
    /// <summary>The socket counts as alive only if some frame arrived this recently.</summary>
    public static readonly TimeSpan RealtimeFreshness = TimeSpan.FromSeconds(75);
    /// <summary>Every table is re-read at least this often while realtime is joined.</summary>
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(540);
    /// <summary>Append-only history is trusted incrementally for this long before it is read whole again.</summary>
    public static readonly TimeSpan DeepReadInterval = TimeSpan.FromHours(6);
    /// <summary>Incremental history re-reads rows recorded this close to the newest row it already holds.</summary>
    public static readonly TimeSpan ActivityOverlap = TimeSpan.FromSeconds(600);
    /// <summary>Poll while realtime is down.</summary>
    public static readonly TimeSpan PollIntervalRealtimeDown = TimeSpan.FromSeconds(60);
    /// <summary>Poll while the socket is deliberately closed because the app sat idle.</summary>
    public static readonly TimeSpan PollIntervalRealtimeSuspended = TimeSpan.FromSeconds(900);
    public static readonly TimeSpan ReconnectBase = TimeSpan.FromSeconds(1);
    /// <summary>A persistent failure must not reconnect twice a minute: every join restarts server work for this client.</summary>
    public static readonly TimeSpan ReconnectCap = TimeSpan.FromSeconds(300);
    public static readonly TimeSpan RealtimeBackgroundGrace = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan RealtimeInactiveGrace = TimeSpan.FromSeconds(300);
    /// <summary>A sync shorter than this never shows a "Syncing" indicator, so quick syncs do not flicker.</summary>
    public static readonly TimeSpan SyncingIndicatorDelay = TimeSpan.FromMilliseconds(500);
    /// <summary>Local edits are not echoed back as "remote" for this long after they were made.</summary>
    public static readonly TimeSpan LocalEditEchoWindow = TimeSpan.FromSeconds(15);
    /// <summary>Phoenix heartbeat interval.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);
    /// <summary>Rejoin the realtime channel when the access token is this close to expiry.</summary>
    public static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromSeconds(90);

    public static TimeSpan PollInterval(bool realtimeConnected, bool realtimeSuspended = false)
    {
        if (realtimeSuspended) return PollIntervalRealtimeSuspended;
        return realtimeConnected ? PollIntervalRealtimeJoined : PollIntervalRealtimeDown;
    }
}

/// <summary>
/// Exponential reconnect delay: 1, 2, 4, 8 ... capped at 300 s, with downward jitter so a fleet of clients does not
/// reconnect in lockstep. The delay lands between 75% and 100% of the nominal step; the cap is never exceeded.
/// </summary>
public sealed class ReconnectBackoff
{
    int _attempt;
    public int Attempt => _attempt;

    /// <param name="jitter">In [0, 1).</param>
    public static TimeSpan Delay(int attempt, double jitter)
    {
        var exponent = Math.Min(Math.Max(attempt, 0), 16);
        var nominal = Math.Min(SyncTiming.ReconnectCap.TotalSeconds, SyncTiming.ReconnectBase.TotalSeconds * Math.Pow(2, exponent));
        var clamped = Math.Min(Math.Max(jitter, 0), 0.999_999);
        return TimeSpan.FromSeconds(nominal * (0.75 + 0.25 * (1 - clamped)));
    }

    public TimeSpan Next(double? jitter = null) => Delay(_attempt++, jitter ?? Random.Shared.NextDouble());
    public void Reset() => _attempt = 0;
}
