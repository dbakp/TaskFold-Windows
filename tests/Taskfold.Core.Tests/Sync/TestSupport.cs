using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>One request the fake transport saw. Headers merge the request's and its content's.</summary>
public sealed record Recorded(HttpMethod Method, string Url, IReadOnlyDictionary<string, string> Headers, string Body, byte[] BodyBytes)
{
    /// <summary>Path and query exactly as the client wrote them (percent-encoding preserved).</summary>
    public string Path
    {
        get
        {
            var scheme = Url.IndexOf("://", StringComparison.Ordinal);
            var slash = scheme < 0 ? 0 : Url.IndexOf('/', scheme + 3);
            return slash < 0 ? "/" : Url[slash..];
        }
    }
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    public JsonObject Json => Rec.ParseObject(Body);
    public bool Is(string method, string pathPrefix) => Method.Method == method && Path.StartsWith(pathPrefix, StringComparison.Ordinal);
}

/// <summary>
/// A transport that never touches the network: it records every request and plays scripted answers.
/// A request nobody scripted gets a 599 whose body says so, which no test expects.
/// </summary>
public sealed class FakeHandler : HttpMessageHandler
{
    sealed class Rule
    {
        public required Func<Recorded, bool> Match;
        public required Func<Recorded, CancellationToken, Task<HttpResponseMessage>> Respond;
        public bool Once;
        public bool Used;
    }

    readonly object _lock = new();
    readonly List<Recorded> _log = [];
    readonly List<Rule> _rules = [];
    readonly List<string>? _timeline;

    public FakeHandler(List<string>? timeline = null) => _timeline = timeline;

    public IReadOnlyList<Recorded> Requests { get { lock (_lock) return _log.ToList(); } }
    public IReadOnlyList<Recorded> Matching(string method, string pathPrefix) => Requests.Where(r => r.Is(method, pathPrefix)).ToList();
    public int Count(string method, string pathPrefix) => Matching(method, pathPrefix).Count;
    public bool Unscripted { get { lock (_lock) return _log.Any(r => _unscripted.Contains(r)); } }
    readonly HashSet<Recorded> _unscripted = [];

    public static HttpResponseMessage Response(int status, string body = "{}")
        => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public FakeHandler On(Func<Recorded, bool> match, Func<Recorded, CancellationToken, Task<HttpResponseMessage>> respond, bool once = false)
    {
        lock (_lock) _rules.Add(new Rule { Match = match, Respond = respond, Once = once });
        return this;
    }

    public FakeHandler Reply(string method, string pathPrefix, int status, string body = "{}", bool once = false)
        => On(r => r.Is(method, pathPrefix), (_, _) => Task.FromResult(Response(status, body)), once);

    public FakeHandler ReplyWith(string method, string pathPrefix, Func<Recorded, (int Status, string Body)> answer, bool once = false)
        => On(r => r.Is(method, pathPrefix), (r, _) => { var (s, b) = answer(r); return Task.FromResult(Response(s, b)); }, once);

    public FakeHandler Fail(string method, string pathPrefix, Exception error, bool once = false)
        => On(r => r.Is(method, pathPrefix), (_, _) => Task.FromException<HttpResponseMessage>(error), once);

    /// <summary>The next matching request waits until the returned source is completed (or the caller cancels).</summary>
    public TaskCompletionSource<(int Status, string Body)> Hold(string method, string pathPrefix, bool once = true)
    {
        var gate = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        On(r => r.Is(method, pathPrefix), async (_, ct) =>
        {
            var (s, b) = await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            return Response(s, b);
        }, once);
        return gate;
    }

    /// <summary>The next matching request never answers; it ends only when the caller cancels (a timeout).</summary>
    public FakeHandler Hang(string method, string pathPrefix)
        => On(r => r.Is(method, pathPrefix), async (_, ct) => { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); return Response(200); }, once: true);

    public void Clear() { lock (_lock) _rules.Clear(); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        byte[] bytes = [];
        if (request.Content is not null)
        {
            foreach (var h in request.Content.Headers) headers[h.Key] = string.Join(",", h.Value);
            bytes = await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        var recorded = new Recorded(request.Method, request.RequestUri!.OriginalString, headers, Encoding.UTF8.GetString(bytes), bytes);
        Rule? rule;
        lock (_lock)
        {
            _log.Add(recorded);
            rule = _rules.FirstOrDefault(r => !(r.Once && r.Used) && r.Match(recorded));
            if (rule is null) _unscripted.Add(recorded); else rule.Used = true;
            _timeline?.Add($"http {recorded.Method.Method} {recorded.Path}");
        }
        if (rule is null) return Response(599, "{\"message\":\"UNSCRIPTED " + recorded.Method + " " + recorded.Path + "\"}");
        return await rule.Respond(recorded, ct).ConfigureAwait(false);
    }
}

/// <summary>A clock tests move by hand. Timers fire, in order, from <see cref="Advance"/>.</summary>
public sealed class ManualTimeProvider : TimeProvider
{
    sealed class ManualTimer : ITimer
    {
        readonly ManualTimeProvider _owner;
        public TimerCallback Callback;
        public object? State;
        public DateTimeOffset? Due;
        public TimeSpan Period;
        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) { _owner = owner; Callback = callback; State = state; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._lock)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            }
            return true;
        }

        public void Dispose() { lock (_owner._lock) { Due = null; _owner._timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    readonly object _lock = new();
    readonly List<ManualTimer> _timers = [];
    DateTimeOffset _now;

    public ManualTimeProvider(DateTimeOffset? start = null) => _now = start ?? new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => GetUtcNow().Ticks;

    /// <summary>Timers waiting to fire (disposed and fired one-shot timers do not count).</summary>
    public int PendingTimers { get { lock (_lock) return _timers.Count(t => t.Due is not null); } }

    /// <summary>Due times of the pending timers, soonest first, as offsets from now.</summary>
    public IReadOnlyList<TimeSpan> PendingDelays { get { lock (_lock) return _timers.Where(t => t.Due is not null).Select(t => t.Due!.Value - _now).OrderBy(x => x).ToList(); } }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_lock) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves the clock forward, firing every timer that falls due on the way, soonest first.</summary>
    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_lock) target = _now + by;
        while (true)
        {
            ManualTimer? next;
            lock (_lock)
            {
                next = _timers.Where(t => t.Due is { } d && d <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null) { _now = target; return; }
                _now = next.Due!.Value > _now ? next.Due!.Value : _now;
                if (next.Period > TimeSpan.Zero) next.Due = _now + next.Period;
                else { next.Due = null; _timers.Remove(next); }
            }
            next.Callback(next.State);
        }
    }
}

public static class Wait
{
    /// <summary>Polls (in real time, briefly) until <paramref name="condition"/> holds; fails the test after the timeout.</summary>
    public static async Task Until(Func<bool> condition, string what = "condition", int timeoutMs = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    /// <summary>Gives the scheduler a moment so a thing that must NOT happen has had its chance to.</summary>
    public static Task Settle(int ms = 60) => Task.Delay(ms);
}

public sealed class MemoryVault(List<string>? timeline = null) : ISessionVault
{
    public Session? Stored;
    public int Saves, Clears;
    public List<Session> Saved { get; } = [];

    public Task<Session?> LoadAsync(CancellationToken ct = default) => Task.FromResult(Stored);

    public Task SaveAsync(Session session, CancellationToken ct = default)
    {
        Stored = session; Saves++; Saved.Add(session); timeline?.Add("vault save " + session.AccessToken);
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken ct = default) { Stored = null; Clears++; timeline?.Add("vault clear"); return Task.CompletedTask; }
}

/// <summary>A test world: a manual clock, a fake transport, an in-memory vault, a temp directory and a scripted "server".</summary>
public sealed class Fx : IAsyncDisposable
{
    public const string Host = "https://example.test";
    public const string Account = "11111111-2222-4333-8444-555555555555";
    public const string Email = "ada@example.test";
    public const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public readonly List<string> Timeline = [];
    public readonly ManualTimeProvider Time = new();
    public readonly FakeHandler Http;
    public readonly MemoryVault Vault;
    public readonly Backend Backend;
    public readonly string Dir = Path.Combine(Path.GetTempPath(), "taskfold-tests-" + Guid.NewGuid().ToString("N"));
    readonly List<IAsyncDisposable> _owned = [];

    // ---- the scripted server
    public readonly Dictionary<string, List<JsonObject>> Remote = new();
    public readonly List<(string Id, string? Team)> BoundaryProjects = [];
    public string BoundaryToken = Token;
    /// <summary>Team roles by project id (default "editor"); "viewer" cannot send tasks.</summary>
    public readonly Dictionary<string, string> BoundaryRoles = [];

    public static BackendConfig Config => new(Host, "anon-key");

    public Fx(bool signedIn = true, double lifetimeSeconds = 3600, string access = "access-1", string refresh = "refresh-1")
    {
        Directory.CreateDirectory(Dir);
        Http = new FakeHandler(Timeline);
        Vault = new MemoryVault(Timeline);
        Backend = new Backend(Config, Http, Vault, Time, signedIn ? MakeSession(access, refresh, lifetimeSeconds) : null);
    }

    public Session MakeSession(string access = "access-1", string refresh = "refresh-1", double lifetimeSeconds = 3600, string account = Account)
        => new(access, refresh, Time.GetUtcNow().ToUnixTimeSeconds() + lifetimeSeconds, new SessionUser(User(account)));

    public static JsonObject User(string id = Account, string email = Email)
        => new() { ["id"] = id, ["email"] = email, ["user_metadata"] = new JsonObject(), ["app_metadata"] = new JsonObject() };

    public string TokenResponse(string access, string refresh, string account = Account, int expiresIn = 3600)
        => new JsonObject { ["access_token"] = access, ["refresh_token"] = refresh, ["expires_in"] = expiresIn, ["token_type"] = "bearer", ["user"] = User(account) }.ToJsonString();

    public SyncEngine NewEngine(SyncEngineOptions? options = null, string? dir = null, Backend? backend = null)
    {
        options ??= new SyncEngineOptions();
        var engine = new SyncEngine(backend ?? Backend, Account, dir ?? Dir, Time, options);
        _owned.Add(engine);
        return engine;
    }

    public static SyncEngineOptions Quiet() => new() { AutoSyncOnCommit = false, Jitter = () => 0 };

    // ---- scripting helpers

    public string BoundaryJson()
    {
        var projects = new JsonArray();
        foreach (var (id, team) in BoundaryProjects)
            projects.Add(new JsonObject { ["id"] = id, ["team_id"] = team, ["role"] = team is null ? "owner" : BoundaryRoles.GetValueOrDefault(id, "editor"), ["archived"] = false, ["can_send_tasks"] = team is null || BoundaryRoles.GetValueOrDefault(id, "editor") != "viewer" });
        var teams = new JsonArray();
        foreach (var team in BoundaryProjects.Select(p => p.Team).Where(t => t is not null).Distinct().OrderBy(t => t, StringComparer.Ordinal))
            teams.Add(new JsonObject { ["id"] = team, ["state"] = "active", ["revision"] = 1, ["access_revision"] = 1 });
        return new JsonObject
        {
            ["workspace_boundary_protocol"] = 1, ["account"] = Account, ["token"] = BoundaryToken, ["native_team_reads_enabled"] = teams.Count > 0, ["setup_paused"] = false,
            ["projects"] = projects, ["teams"] = teams,
        }.ToJsonString();
    }

    /// <summary>Serves the boundary and every table from <see cref="Remote"/> (one page each; unknown tables are empty).</summary>
    public Fx ServeReads()
    {
        Http.On(r => r.Is("POST", "/rest/v1/rpc/taskfold_workspace_boundary"), (_, _) => Task.FromResult(FakeHandler.Response(200, BoundaryJson())));
        Http.On(r => r.Method == HttpMethod.Get && r.Path.StartsWith("/rest/v1/") && r.Path.Contains("?select=*&order="), (r, _) =>
        {
            var table = r.Path["/rest/v1/".Length..r.Path.IndexOf('?')];
            var rows = new JsonArray();
            if (Remote.TryGetValue(table, out var list)) foreach (var row in list) rows.Add(row.DeepClone());
            return Task.FromResult(FakeHandler.Response(200, rows.ToJsonString()));
        });
        return this;
    }

    public static JsonObject Obj(string json) => Rec.ParseObject(json);

    public static JsonObject TaskRow(string id, string title = "Task", string? project = null, string generation = "gen-0")
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = Account, ["title"] = title, ["description"] = "", ["completed"] = false, ["completion_version"] = 0,
            ["priority"] = 4, ["project_id"] = project, ["due_date"] = null, ["completed_at"] = null, ["task_generation"] = generation,
            ["labels"] = new JsonArray(), ["comments"] = new JsonArray(), ["attachments"] = new JsonArray(), ["reminders"] = new JsonArray(),
        };
        return row;
    }

    public static JsonObject Project(string id, string name = "Project") => new() { ["id"] = id, ["user_id"] = Account, ["name"] = name };

    public async ValueTask DisposeAsync()
    {
        foreach (var o in _owned) await o.DisposeAsync();
        Backend.Dispose();
        Http.Dispose();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
