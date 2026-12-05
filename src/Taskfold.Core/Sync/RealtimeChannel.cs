using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What an incoming Phoenix frame means to this client.</summary>
public enum RealtimeFrameKind
{
    /// <summary>Not a frame this client acts on.</summary>
    Ignored,
    /// <summary>Text that is not a JSON object; the connection is treated as broken.</summary>
    Invalid,
    /// <summary>A <c>postgres_changes</c> event: something changed. Only a signal; the REST read stays the source of truth.</summary>
    PostgresChange,
    /// <summary>The join (ref "1") was accepted.</summary>
    JoinOk,
    /// <summary>The join was refused.</summary>
    JoinRefused,
    /// <summary>A reply to a heartbeat.</summary>
    HeartbeatReply,
    /// <summary><c>phx_error</c> or <c>phx_close</c>.</summary>
    Closed,
}

/// <param name="Table">For <see cref="RealtimeFrameKind.PostgresChange"/>: the table named in <c>payload.data.table</c>; null forces a full read.</param>
public sealed record RealtimeFrame(RealtimeFrameKind Kind, string? Table = null, string? Ref = null);

/// <summary>Pure encode/decode of the Supabase Realtime (Phoenix, vsn 1.0.0) frames this client speaks.</summary>
public static class RealtimeFrames
{
    /// <summary>One channel per client; the suffix keeps Windows apart from the Mac and iOS topics.</summary>
    public const string Topic = "realtime:taskfold-windows";
    public const string JoinRef = "1";

    /// <summary>The tables whose changes a visible screen needs within seconds.</summary>
    public static readonly IReadOnlyList<string> Tables =
        ["tasks", "projects", "sections", "labels", "project_collaborators", "profiles", "focus_sessions", "task_comments", "task_mentions", "task_dependencies"];

    /// <summary>Tables whose rows belong to exactly one account, so the server may filter before row-level security.</summary>
    static readonly Dictionary<string, string> OwnerColumn = new() { ["focus_sessions"] = "user_id" };

    /// <summary><c>wss://host/realtime/v1/websocket?apikey=KEY&amp;vsn=1.0.0</c>.</summary>
    public static Uri BuildUrl(BackendConfig config)
    {
        var baseUrl = config.Url.TrimEnd('/');
        var ws = baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + baseUrl[8..]
            : baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + baseUrl[7..] : baseUrl;
        return new Uri(ws + "/realtime/v1/websocket?apikey=" + Uri.EscapeDataString(config.Key) + "&vsn=1.0.0");
    }

    /// <summary>The <c>postgres_changes</c> entries of the join payload. Only focus_sessions carries a <c>user_id</c> filter.</summary>
    public static JsonArray Subscriptions(string account)
    {
        var entries = new JsonArray();
        foreach (var table in Tables)
        {
            var e = new JsonObject { ["event"] = "*", ["schema"] = "public", ["table"] = table };
            if (OwnerColumn.TryGetValue(table, out var column) && Guid.TryParse(account, out _)) e["filter"] = $"{column}=eq.{account.ToLowerInvariant()}";
            entries.Add(e);
        }
        return entries;
    }

    /// <summary>The <c>phx_join</c> frame, carrying the JWT.</summary>
    public static string BuildJoin(string accessToken, string account) => new JsonObject
    {
        ["topic"] = Topic, ["event"] = "phx_join", ["ref"] = JoinRef, ["join_ref"] = JoinRef,
        ["payload"] = new JsonObject
        {
            ["access_token"] = accessToken,
            ["config"] = new JsonObject { ["postgres_changes"] = Subscriptions(account) },
        },
    }.ToJsonString(Rec.Compact);

    /// <summary>The heartbeat frame; <paramref name="reference"/> counts up from 2.</summary>
    public static string BuildHeartbeat(int reference) => new JsonObject
    {
        ["topic"] = "phoenix", ["event"] = "heartbeat", ["payload"] = new JsonObject(), ["ref"] = reference.ToString(System.Globalization.CultureInfo.InvariantCulture),
    }.ToJsonString(Rec.Compact);

    public static RealtimeFrame Parse(string text)
    {
        JsonObject? o;
        try { o = Rec.Parse(text) as JsonObject; } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { o = null; }
        if (o is null) return new RealtimeFrame(RealtimeFrameKind.Invalid);
        var reference = o.Str("ref");
        switch (o.Str("event"))
        {
            case "postgres_changes":
                return new RealtimeFrame(RealtimeFrameKind.PostgresChange, o.Obj("payload")?.Obj("data")?.Str("table") is { Length: > 0 } t ? t : null, reference);
            case "phx_reply" when reference == JoinRef:
                return new RealtimeFrame(o.Obj("payload")?.Str("status") == "ok" ? RealtimeFrameKind.JoinOk : RealtimeFrameKind.JoinRefused, null, reference);
            case "phx_reply":
                return new RealtimeFrame(RealtimeFrameKind.HeartbeatReply, null, reference);
            case "phx_error" or "phx_close":
                return new RealtimeFrame(RealtimeFrameKind.Closed, null, reference);
            default:
                return new RealtimeFrame(RealtimeFrameKind.Ignored, null, reference);
        }
    }
}

/// <summary>A text WebSocket, small enough to fake in tests.</summary>
public interface IRealtimeSocket : IAsyncDisposable
{
    Task ConnectAsync(Uri url, CancellationToken ct);
    Task SendAsync(string text, CancellationToken ct);
    /// <summary>The next complete text message, or null when the peer closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

public interface IRealtimeSocketFactory { IRealtimeSocket Create(); }

/// <summary>The production socket factory, over <see cref="ClientWebSocket"/>.</summary>
public sealed class ClientWebSocketFactory : IRealtimeSocketFactory
{
    public IRealtimeSocket Create() => new ClientWebSocketAdapter();

    sealed class ClientWebSocketAdapter : IRealtimeSocket
    {
        readonly ClientWebSocket _socket = new();

        public Task ConnectAsync(Uri url, CancellationToken ct) => _socket.ConnectAsync(url, ct);

        public Task SendAsync(string text, CancellationToken ct)
            => _socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, ct);

        public async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 4_000_000) throw new InvalidDataException("Realtime message too large.");
                if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        public async Task CloseAsync(CancellationToken ct)
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                try { await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "going away", ct).ConfigureAwait(false); } catch (WebSocketException) { }
        }

        public ValueTask DisposeAsync() { _socket.Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>
/// One realtime connection with reconnect. It never applies payloads: a change only signals "something changed", which is
/// debounced (250 ms) into one sync request. Each successful join requests one sync to catch up. The channel rejoins before the access token
/// expires (within 90 s), and a dropped or refused connection reconnects with exponential backoff and jitter (1 s doubling, cap 300 s).
/// </summary>
public sealed class RealtimeChannel : IAsyncDisposable
{
    readonly Backend _backend;
    readonly IRealtimeSocketFactory _sockets;
    readonly Func<CancellationToken, Task> _requestSync;
    readonly TimeProvider _time;
    readonly Func<double> _jitter;
    readonly TimeSpan _debounce;
    readonly ReconnectBackoff _backoff = new();
    readonly object _gate = new();
    readonly CancellationTokenSource _lifetime = new();
    CancellationTokenSource? _debounceCts;
    CancellationTokenSource? _waitCts;
    bool _joined;
    DateTimeOffset? _lastFrame;

    /// <summary>Raised with true when the join is confirmed and false when the connection ends.</summary>
    public event Action<bool>? ConnectionChanged;
    /// <summary>Raised for every change event with the table it named (null: nothing can be ruled out).</summary>
    public event Action<string?>? TableChanged;

    public RealtimeChannel(Backend backend, IRealtimeSocketFactory sockets, Func<CancellationToken, Task> requestSync,
        TimeProvider? time = null, Func<double>? jitter = null, TimeSpan? debounce = null)
    {
        _backend = backend; _sockets = sockets; _requestSync = requestSync;
        _time = time ?? backend.Time;
        _jitter = jitter ?? (() => Random.Shared.NextDouble());
        _debounce = debounce ?? SyncTiming.RealtimeDebounce;
    }

    public bool IsJoined => _joined;
    /// <summary>When any frame (event or heartbeat reply) last arrived.</summary>
    public DateTimeOffset? LastFrameAt => _lastFrame;
    /// <summary>Consecutive reconnect attempts since the last confirmed join.</summary>
    public int ReconnectAttempts => _backoff.Attempt;

    /// <summary>Cuts a pending reconnect delay short (the network just came back).</summary>
    public void Wake() { lock (_gate) _waitCts?.Cancel(); }

    /// <summary>Runs until cancelled: connect, join, listen; on any end, wait out the backoff and reconnect.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try { await RunConnectionAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception e) when (e is BackendException or WebSocketException or IOException or InvalidDataException or HttpRequestException or RealtimeRefusedException) { }
                SetJoined(false);
                if (token.IsCancellationRequested) break;
                var delay = _backoff.Next(_jitter());
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                lock (_gate) _waitCts = wait;
                try { await Task.Delay(delay, _time, wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                finally { lock (_gate) _waitCts = null; }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            SetJoined(false);
            CancelDebounce();
        }
    }

    sealed class RealtimeRefusedException : Exception { public RealtimeRefusedException() : base("Realtime subscription was refused.") { } }

    void SetJoined(bool joined)
    {
        bool changed;
        lock (_gate) { changed = _joined != joined; _joined = joined; }
        if (changed) ConnectionChanged?.Invoke(joined);
    }

    async Task RunConnectionAsync(CancellationToken ct)
    {
        var session = await _backend.GetFreshSessionAsync(ct).ConfigureAwait(false);
        await using var socket = _sockets.Create();
        await socket.ConnectAsync(RealtimeFrames.BuildUrl(_backend.Config), ct).ConfigureAwait(false);
        await socket.SendAsync(RealtimeFrames.BuildJoin(session.AccessToken, session.User.Id), ct).ConfigureAwait(false);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = HeartbeatAsync(socket, connection.Token);
        var receive = ReceiveAsync(socket, connection.Token);
        try
        {
            var finished = await Task.WhenAny(heartbeat, receive).ConfigureAwait(false);
            connection.Cancel();
            await finished.ConfigureAwait(false);
        }
        finally
        {
            connection.Cancel();
            try { await socket.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
            await Task.WhenAll(heartbeat, receive).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a heartbeat every 25 s; ends (so the connection rejoins with a fresh token) when the token is within 90 s of expiry.</summary>
    async Task HeartbeatAsync(IRealtimeSocket socket, CancellationToken ct)
    {
        var reference = 2;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(SyncTiming.HeartbeatInterval, _time, ct).ConfigureAwait(false);
            if (_backend.Session is not { } s || s.ExpiresWithin(_time.GetUtcNow(), SyncTiming.TokenRefreshMargin.TotalSeconds)) return;
            await socket.SendAsync(RealtimeFrames.BuildHeartbeat(reference++), ct).ConfigureAwait(false);
        }
    }

    async Task ReceiveAsync(IRealtimeSocket socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var text = await socket.ReceiveAsync(ct).ConfigureAwait(false);
            if (text is null) return;
            _lastFrame = _time.GetUtcNow();
            var frame = RealtimeFrames.Parse(text);
            switch (frame.Kind)
            {
                case RealtimeFrameKind.PostgresChange:
                    TableChanged?.Invoke(frame.Table);
                    SignalChange();
                    break;
                case RealtimeFrameKind.JoinOk:
                    if (!_joined)
                    {
                        _backoff.Reset();
                        SetJoined(true);
                        // Catch up on anything missed while the socket was down, without stalling the receive loop.
                        _ = SafeRequestSyncAsync();
                    }
                    break;
                case RealtimeFrameKind.JoinRefused: throw new RealtimeRefusedException();
                case RealtimeFrameKind.Closed: throw new IOException("Realtime connection interrupted.");
                case RealtimeFrameKind.Invalid: throw new InvalidDataException("Realtime sent an unreadable frame.");
            }
        }
    }

    async Task SafeRequestSyncAsync()
    {
        try { await _requestSync(_lifetime.Token).ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException or BackendException) { }
    }

    /// <summary>Collapses a burst of change events into one sync request after a quiet period (250 ms).</summary>
    void SignalChange()
    {
        var cts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _debounceCts, cts);
        old?.Cancel();
        _ = Task.Delay(_debounce, _time, cts.Token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) _ = SafeRequestSyncAsync();
        }, TaskScheduler.Default);
    }

    void CancelDebounce() => Interlocked.Exchange(ref _debounceCts, null)?.Cancel();

    public ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        CancelDebounce();
        return ValueTask.CompletedTask;
    }
}
