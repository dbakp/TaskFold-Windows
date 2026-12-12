using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// A speech engine that never touches a microphone or the network: it plays a script when listening starts and ends when asked to
/// finish. Used by previews and self tests; <see cref="Emit"/> sends more events by hand.
/// </summary>
public sealed class FakeSpeechSession : ISpeechSession
{
    readonly IReadOnlyList<LiveSpeechEvent> _onStart;
    readonly IReadOnlyList<LiveSpeechEvent> _onFinish;
    Action<LiveSpeechEvent>? _send;

    /// <param name="onStart">Events sent as soon as listening starts.</param>
    /// <param name="onFinish">Events sent when asked to finish, before the engine ends.</param>
    public FakeSpeechSession(IEnumerable<LiveSpeechEvent> onStart, IEnumerable<LiveSpeechEvent>? onFinish = null)
    {
        _onStart = onStart.ToList(); _onFinish = (onFinish ?? []).ToList();
    }

    /// <summary>How many times listening started.</summary>
    public int Starts { get; private set; }
    /// <summary>True once finish was requested.</summary>
    public bool Finished { get; private set; }
    /// <summary>True once cancelled.</summary>
    public bool Cancelled { get; private set; }
    /// <summary>The language asked for.</summary>
    public string? Language { get; private set; }

    /// <summary>Sends an event now.</summary>
    public void Emit(LiveSpeechEvent e) => _send?.Invoke(e);

    /// <inheritdoc />
    public Task StartAsync(string? language, Action<LiveSpeechEvent> send)
    {
        Starts++; Language = language; _send = send;
        foreach (var e in _onStart) send(e);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task FinishAsync()
    {
        Finished = true;
        foreach (var e in _onFinish) Emit(e);
        Emit(new LiveSpeechEvent.Ended());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Cancel() { Cancelled = true; _send = null; }

    /// <inheritdoc />
    public void Dispose() { }

    /// <summary>A speaker who says three tasks, with the last one still being recognised.</summary>
    public static FakeSpeechSession Sample(bool withLevels = true)
    {
        var events = new List<LiveSpeechEvent> { new LiveSpeechEvent.Listening() };
        if (withLevels) for (var i = 0; i < 74; i++) events.Add(new LiveSpeechEvent.Level((float)(0.15 + 0.7 * Math.Abs(Math.Sin(i * 0.37)) * (i % 5 == 0 ? 0.5 : 1))));
        events.Add(Final("Call Anna tomorrow at nine", 0, 3.1));
        events.Add(Final("and also send the invoice to the Acme team on friday p1", 3.6, 8));
        events.Add(new LiveSpeechEvent.Update(new LiveUpdate.Volatile("oh and book the dentist")));
        return new FakeSpeechSession(events, [Final("oh and book the dentist", 9.4, 11)]);
    }

    /// <summary>A speaker who has not said anything yet.</summary>
    public static FakeSpeechSession Silent() => new([new LiveSpeechEvent.Listening()]);

    /// <summary>An engine that cannot start for the given reason.</summary>
    public static FakeSpeechSession Blocked(LiveSpeechEvent reason) => new([reason]);

    static LiveSpeechEvent Final(string text, double start, double end) => new LiveSpeechEvent.Update(new LiveUpdate.Final(text, start, end));
}
