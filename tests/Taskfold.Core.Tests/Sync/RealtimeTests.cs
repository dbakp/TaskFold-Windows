using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Taskfold.Core.Tests;

public class RealtimeFrameTests
{
    const string Account = "AABBCCDD-1111-4222-8333-444455556666";

    [Fact]
    public void TheUrlIsSecureWebSocketWithTheKeyAndProtocolVersion()
        => Assert.Equal("wss://example.test/realtime/v1/websocket?apikey=anon-key&vsn=1.0.0", RealtimeFrames.BuildUrl(Fx.Config).ToString());

    [Fact]
    public void ALoopbackDevelopmentUrlUsesPlainWebSocket()
        => Assert.Equal("ws://127.0.0.1:54321/realtime/v1/websocket?apikey=k&vsn=1.0.0", RealtimeFrames.BuildUrl(new BackendConfig("http://127.0.0.1:54321/", "k")).ToString());

    [Fact]
    public void TheKeyIsEscapedInTheUrl()
        => Assert.Contains("apikey=a%26b%3Dc", RealtimeFrames.BuildUrl(new BackendConfig("https://example.test", "a&b=c")).ToString());

    [Fact]
    public void TheJoinFrameCarriesTheTopicRefsAndTheJwt()
    {
        var join = Rec.ParseObject(RealtimeFrames.BuildJoin("the.jwt.token", Account));
        Assert.Equal("realtime:taskfold-windows", join.Str("topic"));
        Assert.Equal("phx_join", join.Str("event"));
        Assert.Equal("1", join.Str("ref"));
        Assert.Equal("1", join.Str("join_ref"));
        Assert.Equal("the.jwt.token", join.Obj("payload")!.Str("access_token"));
    }

    [Fact]
    public void TheJoinSubscribesToEveryWatchedTableOnThePublicSchema()
    {
        var entries = Rec.ParseObject(RealtimeFrames.BuildJoin("t", Account)).Obj("payload")!.Obj("config")!.Arr("postgres_changes")!.Select(n => n!.AsObject()).ToList();
        Assert.Equal(
            ["tasks", "projects", "sections", "labels", "project_collaborators", "profiles", "focus_sessions", "task_comments", "task_mentions", "task_dependencies"],
            entries.Select(e => e.Str("table")!).ToArray());
        Assert.All(entries, e => { Assert.Equal("*", e.Str("event")); Assert.Equal("public", e.Str("schema")); });
    }

    [Fact]
    public void OnlyFocusSessionsCarryAnOwnerFilterWithTheLowercaseAccount()
    {
        var entries = Rec.ParseObject(RealtimeFrames.BuildJoin("t", Account)).Obj("payload")!.Obj("config")!.Arr("postgres_changes")!.Select(n => n!.AsObject()).ToList();
        var filtered = entries.Where(e => e.ContainsKey("filter")).ToList();
        var focus = Assert.Single(filtered);
        Assert.Equal("focus_sessions", focus.Str("table"));
        Assert.Equal("user_id=eq.aabbccdd-1111-4222-8333-444455556666", focus.Str("filter"));
    }

    [Fact]
    public void ANonUuidAccountNeverBuildsAFilter()
    {
        var entries = Rec.ParseObject(RealtimeFrames.BuildJoin("t", "not a uuid; drop table")).Obj("payload")!.Obj("config")!.Arr("postgres_changes")!;
        Assert.DoesNotContain(entries, e => e!.AsObject().ContainsKey("filter"));
    }

    [Fact]
    public void AHeartbeatIsTheReservedPhoenixTopicWithACountingRef()
    {
        var beat = Rec.ParseObject(RealtimeFrames.BuildHeartbeat(7));
        Assert.Equal("phoenix", beat.Str("topic"));
        Assert.Equal("heartbeat", beat.Str("event"));
        Assert.Equal("7", beat.Str("ref"));
        Assert.Empty(beat.Obj("payload")!);
    }

    [Fact]
    public void ARealPostgresChangesFrameNamesItsTable()
    {
        const string frame = """{"ref":null,"topic":"realtime:taskfold-windows","event":"postgres_changes","payload":{"ids":[41234],"data":{"schema":"public","table":"tasks","commit_timestamp":"2026-06-01T12:00:00Z","type":"UPDATE","columns":[{"name":"id","type":"uuid"}],"record":{"id":"t1"},"old_record":{"id":"t1"},"errors":null}}}""";
        var parsed = RealtimeFrames.Parse(frame);
        Assert.Equal(RealtimeFrameKind.PostgresChange, parsed.Kind);
        Assert.Equal("tasks", parsed.Table);
    }

    [Fact]
    public void AChangeWithoutATableStillSignalsThatSomethingChanged()
    {
        var parsed = RealtimeFrames.Parse("""{"event":"postgres_changes","payload":{},"ref":null,"topic":"x"}""");
        Assert.Equal(RealtimeFrameKind.PostgresChange, parsed.Kind);
        Assert.Null(parsed.Table);
    }

    [Fact]
    public void TheJoinReplyIsToldApartFromHeartbeatReplies()
    {
        Assert.Equal(RealtimeFrameKind.JoinOk, RealtimeFrames.Parse("""{"event":"phx_reply","payload":{"status":"ok","response":{}},"ref":"1","topic":"t"}""").Kind);
        Assert.Equal(RealtimeFrameKind.JoinRefused, RealtimeFrames.Parse("""{"event":"phx_reply","payload":{"status":"error","response":{"reason":"nope"}},"ref":"1","topic":"t"}""").Kind);
        Assert.Equal(RealtimeFrameKind.HeartbeatReply, RealtimeFrames.Parse("""{"event":"phx_reply","payload":{"status":"ok","response":{}},"ref":"2","topic":"phoenix"}""").Kind);
    }

    [Theory]
    [InlineData("""{"event":"phx_error","payload":{},"ref":"1","topic":"t"}""")]
    [InlineData("""{"event":"phx_close","payload":{},"ref":null,"topic":"t"}""")]
    public void ErrorsAndClosesMeanTheChannelEnded(string frame) => Assert.Equal(RealtimeFrameKind.Closed, RealtimeFrames.Parse(frame).Kind);

    [Theory]
    [InlineData("""{"event":"presence_state","payload":{},"ref":null,"topic":"t"}""")]
    [InlineData("""{"event":"system","payload":{"status":"ok"},"ref":null,"topic":"t"}""")]
    [InlineData("{}")]
    public void OtherFramesAreIgnored(string frame) => Assert.Equal(RealtimeFrameKind.Ignored, RealtimeFrames.Parse(frame).Kind);

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("\"just a string\"")]
    public void UnreadableTextIsInvalid(string text) => Assert.Equal(RealtimeFrameKind.Invalid, RealtimeFrames.Parse(text).Kind);
}

public class SyncTimingTests
{
    [Fact]
    public void ConstantsMatchTheMacClient()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), SyncTiming.RealtimeDebounce);
        Assert.Equal(TimeSpan.FromSeconds(600), SyncTiming.PollIntervalRealtimeJoined);
        Assert.Equal(TimeSpan.FromSeconds(60), SyncTiming.PollIntervalRealtimeDown);
        Assert.Equal(TimeSpan.FromSeconds(900), SyncTiming.PollIntervalRealtimeSuspended);
        Assert.Equal(TimeSpan.FromSeconds(25), SyncTiming.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromSeconds(90), SyncTiming.TokenRefreshMargin);
        Assert.Equal(TimeSpan.FromSeconds(1), SyncTiming.ReconnectBase);
        Assert.Equal(TimeSpan.FromSeconds(300), SyncTiming.ReconnectCap);
        Assert.Equal(TimeSpan.FromSeconds(30), SyncTiming.PollWaitSlice);
        Assert.Equal(TimeSpan.FromMilliseconds(500), SyncTiming.SyncingIndicatorDelay);
    }

    [Theory]
    [InlineData(false, false, 60)]
    [InlineData(true, false, 600)]
    [InlineData(false, true, 900)]
    [InlineData(true, true, 900)]
    public void ThePollIntervalFollowsTheRealtimeState(bool connected, bool suspended, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), SyncTiming.PollInterval(connected, suspended));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    [InlineData(8, 256)]
    [InlineData(9, 300)]
    [InlineData(40, 300)]
    public void TheBackoffDoublesFromOneSecondAndStopsAtThreeHundred(int attempt, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), ReconnectBackoff.Delay(attempt, 0));

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(20)]
    public void JitterOnlyShortensTheDelayByAtMostAQuarter(int attempt)
    {
        var nominal = ReconnectBackoff.Delay(attempt, 0).TotalSeconds;
        foreach (var jitter in new[] { 0.0, 0.25, 0.5, 0.75, 0.999999 })
        {
            var d = ReconnectBackoff.Delay(attempt, jitter).TotalSeconds;
            Assert.InRange(d, nominal * 0.75 - 1e-6, nominal + 1e-6);
            Assert.True(d <= 300);
        }
        Assert.Equal(nominal * 0.75, ReconnectBackoff.Delay(attempt, 0.999999).TotalSeconds, 3);
    }

    [Fact]
    public void TheBackoffObjectCountsAttemptsAndResets()
    {
        var b = new ReconnectBackoff();
        Assert.Equal(TimeSpan.FromSeconds(1), b.Next(0));
        Assert.Equal(TimeSpan.FromSeconds(2), b.Next(0));
        Assert.Equal(2, b.Attempt);
        b.Reset();
        Assert.Equal(0, b.Attempt);
        Assert.Equal(TimeSpan.FromSeconds(1), b.Next(0));
    }
}

public class RealtimeChannelTests
{
    sealed class FakeSocket : IRealtimeSocket
    {
        readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
        public Uri? Url;
        public Exception? ConnectError;
        public bool Closed, Disposed;
        public readonly List<string> Sent = [];

        public Task ConnectAsync(Uri url, CancellationToken ct)
        {
            if (ConnectError is not null) throw ConnectError;
            Url = url;
            return Task.CompletedTask;
        }

        public Task SendAsync(string text, CancellationToken ct) { lock (Sent) Sent.Add(text); return Task.CompletedTask; }
        public async Task<string?> ReceiveAsync(CancellationToken ct) => await _incoming.Reader.ReadAsync(ct);
        public Task CloseAsync(CancellationToken ct) { Closed = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

        public void Push(string text) => _incoming.Writer.TryWrite(text);
        public void PeerCloses() => _incoming.Writer.TryWrite(null);
        public int SentCount { get { lock (Sent) return Sent.Count; } }
        public List<JsonObject> Frames { get { lock (Sent) return Sent.Select(Rec.ParseObject).ToList(); } }
    }

    sealed class FakeFactory : IRealtimeSocketFactory
    {
        public readonly List<FakeSocket> Created = [];
        public Action<FakeSocket, int>? Setup;
        public IRealtimeSocket Create()
        {
            var s = new FakeSocket();
            lock (Created) { Setup?.Invoke(s, Created.Count); Created.Add(s); }
            return s;
        }
        public int Count { get { lock (Created) return Created.Count; } }
        public FakeSocket this[int i] { get { lock (Created) return Created[i]; } }
    }

    sealed class Rig : IAsyncDisposable
    {
        public readonly Fx Fx;
        public readonly FakeFactory Sockets = new();
        public readonly RealtimeChannel Channel;
        public readonly List<bool> Connections = [];
        public readonly List<string?> Changes = [];
        readonly CancellationTokenSource _cts = new();
        int _syncs;
        public Task Run;

        public int Syncs => Volatile.Read(ref _syncs);

        public Rig(double lifetimeSeconds = 3600, Action<FakeSocket, int>? setup = null, bool start = true)
        {
            Fx = new Fx(lifetimeSeconds: lifetimeSeconds);
            Sockets.Setup = setup;
            Channel = new RealtimeChannel(Fx.Backend, Sockets, _ => { Interlocked.Increment(ref _syncs); return Task.CompletedTask; }, Fx.Time, () => 0);
            Channel.ConnectionChanged += c => { lock (Connections) Connections.Add(c); };
            Channel.TableChanged += t => { lock (Changes) Changes.Add(t); };
            Run = start ? Channel.RunAsync(_cts.Token) : Task.CompletedTask;
        }

        public void Stop() => _cts.Cancel();

        public const string JoinOk = """{"topic":"realtime:taskfold-windows","event":"phx_reply","payload":{"status":"ok","response":{}},"ref":"1"}""";
        public const string Change = """{"topic":"realtime:taskfold-windows","event":"postgres_changes","payload":{"data":{"schema":"public","table":"tasks","type":"UPDATE"}},"ref":null}""";

        public async Task<FakeSocket> ConnectedAsync(int index = 0)
        {
            await Wait.Until(() => Sockets.Count > index && Sockets[index].SentCount >= 1, $"socket {index} to send its join");
            return Sockets[index];
        }

        public async Task<FakeSocket> JoinedAsync(int index = 0)
        {
            var s = await ConnectedAsync(index);
            s.Push(JoinOk);
            await Wait.Until(() => Channel.IsJoined, "the join to be confirmed");
            return s;
        }

        public int ChangeCount { get { lock (Changes) return Changes.Count; } }
        public bool HasTimer(TimeSpan delay) => Fx.Time.PendingDelays.Contains(delay);

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            await Channel.DisposeAsync();
            await Fx.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------ connect and join

    [Fact]
    public async Task ItConnectsToTheRealtimeUrlAndJoinsWithTheCurrentToken()
    {
        await using var rig = new Rig();
        var socket = await rig.ConnectedAsync();
        Assert.Equal("wss://example.test/realtime/v1/websocket?apikey=anon-key&vsn=1.0.0", socket.Url!.ToString());
        var join = socket.Frames[0];
        Assert.Equal("phx_join", join.Str("event"));
        Assert.Equal("access-1", join.Obj("payload")!.Str("access_token"));
        Assert.False(rig.Channel.IsJoined); // not until the server says so
    }

    [Fact]
    public async Task AConfirmedJoinReportsConnectedAndRequestsOneCatchUpSync()
    {
        await using var rig = new Rig();
        await rig.JoinedAsync();
        await Wait.Until(() => rig.Syncs == 1, "the catch-up sync");
        Assert.Equal([true], rig.Connections.ToArray());
        await Wait.Settle();
        Assert.Equal(1, rig.Syncs);
    }

    [Fact]
    public async Task ARefusedJoinReconnectsAfterTheBackoffAndNeverSyncs()
    {
        await using var rig = new Rig();
        var first = await rig.ConnectedAsync();
        first.Push("""{"topic":"t","event":"phx_reply","payload":{"status":"error","response":{"reason":"unauthorized"}},"ref":"1"}""");
        await Wait.Until(() => rig.Fx.Time.PendingTimers >= 1 && first.Closed, "the backoff");
        Assert.False(rig.Channel.IsJoined);
        Assert.Equal(0, rig.Syncs);
        Assert.True(rig.HasTimer(TimeSpan.FromSeconds(1)));
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.ConnectedAsync(1);
        Assert.Equal(2, rig.Sockets.Count);
    }

    // ------------------------------------------------------------------ changes -> debounced sync

    [Fact]
    public async Task AChangeTriggersASyncOnlyAfterAQuarterSecondOfQuiet()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        await Wait.Until(() => rig.Syncs == 1, "the catch-up sync");

        socket.Push(Rig.Change);
        await Wait.Until(() => rig.ChangeCount == 1 && rig.HasTimer(TimeSpan.FromMilliseconds(250)), "the debounce timer");
        Assert.Equal("tasks", Assert.Single(rig.Changes));
        rig.Fx.Time.Advance(TimeSpan.FromMilliseconds(249));
        await Wait.Settle();
        Assert.Equal(1, rig.Syncs);
        rig.Fx.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Wait.Until(() => rig.Syncs == 2, "the debounced sync");
    }

    [Fact]
    public async Task ABurstOfChangesCollapsesIntoOneSync()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        await Wait.Until(() => rig.Syncs == 1, "the catch-up sync");

        for (var i = 1; i <= 5; i++)
        {
            socket.Push(Rig.Change);
            await Wait.Until(() => rig.ChangeCount == i && rig.HasTimer(TimeSpan.FromMilliseconds(250)), $"change {i}");
            rig.Fx.Time.Advance(TimeSpan.FromMilliseconds(200)); // each arrives before the previous quiet period ends
        }
        await Wait.Settle();
        Assert.Equal(1, rig.Syncs);
        rig.Fx.Time.Advance(TimeSpan.FromMilliseconds(50));
        await Wait.Until(() => rig.Syncs == 2, "the one debounced sync");
        await Wait.Settle();
        Assert.Equal(2, rig.Syncs);
    }

    [Fact]
    public async Task ChangesWithoutATableStillCountAsChanges()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        socket.Push("""{"topic":"t","event":"postgres_changes","payload":{},"ref":null}""");
        await Wait.Until(() => rig.ChangeCount == 1, "the change");
        Assert.Null(rig.Changes[0]);
    }

    // ------------------------------------------------------------------ heartbeat and token rejoin

    [Fact]
    public async Task AHeartbeatIsSentEveryTwentyFiveSecondsCountingUpFromTwo()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(25)), "the heartbeat timer");

        rig.Fx.Time.Advance(TimeSpan.FromSeconds(24));
        await Wait.Settle();
        Assert.Equal(1, socket.SentCount);

        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => socket.SentCount == 2, "the first heartbeat");
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(25)), "the next heartbeat timer");
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(25));
        await Wait.Until(() => socket.SentCount == 3, "the second heartbeat");

        var frames = socket.Frames;
        Assert.Equal(["phx_join", "heartbeat", "heartbeat"], frames.Select(f => f.Str("event")!).ToArray());
        Assert.Equal("2", frames[1].Str("ref"));
        Assert.Equal("3", frames[2].Str("ref"));
        Assert.Equal("phoenix", frames[1].Str("topic"));
    }

    [Fact]
    public async Task TheChannelRejoinsWithAFreshTokenBeforeTheOldOneExpires()
    {
        await using var rig = new Rig(lifetimeSeconds: 100);
        rig.Fx.Http.Reply("POST", "/auth/v1/token?grant_type=refresh_token", 200, rig.Fx.TokenResponse("access-2", "refresh-2"));
        var first = await rig.JoinedAsync();
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(25)), "the heartbeat timer");

        // 25 s later the token has 75 s left: inside the 90 s margin, so the connection is renewed instead of beating.
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(25));
        await Wait.Until(() => first.Closed && !rig.Channel.IsJoined, "the old connection to end");
        Assert.Equal(1, first.SentCount); // no heartbeat went out on a token about to expire
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "the reconnect delay");
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));

        var second = await rig.ConnectedAsync(1);
        Assert.Equal("access-2", second.Frames[0].Obj("payload")!.Str("access_token"));
        Assert.Equal(1, rig.Fx.Http.Count("POST", "/auth/v1/token?grant_type=refresh_token"));
    }

    [Fact]
    public async Task AHeartbeatReplyRefreshesTheLastFrameTime()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        var before = rig.Channel.LastFrameAt;
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(10));
        socket.Push("""{"topic":"phoenix","event":"phx_reply","payload":{"status":"ok","response":{}},"ref":"2"}""");
        await Wait.Until(() => rig.Channel.LastFrameAt > before, "the frame time to move");
    }

    // ------------------------------------------------------------------ reconnect

    [Fact]
    public async Task APeerThatClosesTheSocketIsReconnectedAfterOneSecond()
    {
        await using var rig = new Rig();
        var first = await rig.JoinedAsync();
        first.PeerCloses();
        await Wait.Until(() => !rig.Channel.IsJoined && rig.HasTimer(TimeSpan.FromSeconds(1)), "the reconnect delay");
        Assert.Equal([true, false], rig.Connections.ToArray());
        Assert.Equal(1, rig.Sockets.Count);

        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await rig.JoinedAsync(1);
        Assert.NotSame(first, second);
        await Wait.Until(() => rig.Syncs == 2, "a catch-up sync after each join");
        Assert.True(first.Disposed);
    }

    [Fact]
    public async Task AnErrorFrameEndsTheConnectionAndReconnects()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        socket.Push("""{"topic":"t","event":"phx_error","payload":{},"ref":"1"}""");
        await Wait.Until(() => !rig.Channel.IsJoined && rig.HasTimer(TimeSpan.FromSeconds(1)), "the reconnect delay");
    }

    [Fact]
    public async Task AnUnreadableFrameEndsTheConnectionAndReconnects()
    {
        await using var rig = new Rig();
        var socket = await rig.JoinedAsync();
        socket.Push("<<garbage>>");
        await Wait.Until(() => !rig.Channel.IsJoined && rig.HasTimer(TimeSpan.FromSeconds(1)), "the reconnect delay");
    }

    [Fact]
    public async Task RepeatedFailuresBackOffExponentially()
    {
        await using var rig = new Rig(setup: (s, i) => { if (i < 4) s.ConnectError = new WebSocketException("refused"); });
        foreach (var seconds in new[] { 1, 2, 4, 8 })
        {
            await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(seconds)), $"a {seconds} s delay");
            rig.Fx.Time.Advance(TimeSpan.FromSeconds(seconds));
        }
        await rig.ConnectedAsync(4); // the fifth attempt connects
        Assert.Equal(4, rig.Channel.ReconnectAttempts);
    }

    [Fact]
    public async Task AConfirmedJoinResetsTheBackoff()
    {
        await using var rig = new Rig(setup: (s, i) => { if (i < 2) s.ConnectError = new WebSocketException("refused"); });
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "the first delay");
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(2)), "the second delay");
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(2));
        await rig.JoinedAsync(2);
        Assert.Equal(0, rig.Channel.ReconnectAttempts);
        rig.Sockets[2].PeerCloses();
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "a fresh one-second delay");
    }

    [Fact]
    public async Task WakeCutsTheReconnectDelayShort()
    {
        await using var rig = new Rig(setup: (s, i) => { if (i == 0) s.ConnectError = new WebSocketException("refused"); });
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "the delay");
        rig.Channel.Wake(); // the network just came back; no clock movement needed
        await rig.ConnectedAsync(1);
        Assert.Equal(2, rig.Sockets.Count);
    }

    [Fact]
    public async Task ASessionThatNeedsSignInEndsTheAttemptAndTriesAgainLater()
    {
        await using var rig = new Rig(start: false);
        await rig.Fx.Backend.ClearSessionAsync();
        var run = rig.Channel.RunAsync(CancellationToken.None);
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "the delay after the failed attempt");
        Assert.Equal(0, rig.Sockets.Count); // never connected without a token
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(2)), "the longer delay");
        await rig.Channel.DisposeAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------ shutdown

    [Fact]
    public async Task CancellingStopsTheChannelClosesTheSocketAndReportsDisconnected()
    {
        var rig = new Rig();
        var socket = await rig.JoinedAsync();
        rig.Stop();
        await rig.Run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(socket.Closed);
        Assert.True(socket.Disposed);
        Assert.False(rig.Channel.IsJoined);
        Assert.Equal([true, false], rig.Connections.ToArray());
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task CancellingDuringTheBackoffEndsPromptlyWithNoNewConnection()
    {
        var rig = new Rig(setup: (s, i) => s.ConnectError = new WebSocketException("refused"));
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromSeconds(1)), "the delay");
        rig.Stop();
        await rig.Run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rig.Sockets.Count);
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task APendingDebouncedSyncIsDroppedOnShutdown()
    {
        var rig = new Rig();
        var socket = await rig.JoinedAsync();
        await Wait.Until(() => rig.Syncs == 1, "the catch-up sync");
        socket.Push(Rig.Change);
        await Wait.Until(() => rig.HasTimer(TimeSpan.FromMilliseconds(250)), "the debounce");
        rig.Stop();
        await rig.Run.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Fx.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Settle();
        Assert.Equal(1, rig.Syncs);
        await rig.DisposeAsync();
    }
}
