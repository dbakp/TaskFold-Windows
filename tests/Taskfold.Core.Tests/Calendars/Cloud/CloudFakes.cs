using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>A transport that records requests and answers from a function. No network.</summary>
sealed class FakeHttp : ICloudHttp
{
    public List<CloudHttpRequest> Requests { get; } = new();
    public Func<CloudHttpRequest, CloudHttpResponse> Handler { get; set; } = _ => new CloudHttpResponse(404, "");
    public Task<CloudHttpResponse> SendAsync(CloudHttpRequest request, CancellationToken cancel) { Requests.Add(request); return Task.FromResult(Handler(request)); }
    public static CloudHttpResponse Json(object body, int status = 200) => new(status, body is string s ? s : System.Text.Json.JsonSerializer.Serialize(body));
}

sealed class FakeBrowser : IBrowserLauncher
{
    public List<string> Opened { get; } = new();
    public Action<string>? OnOpen { get; set; }
    public void Open(string url) { Opened.Add(url); OnOpen?.Invoke(url); }
}

/// <summary>A loopback that answers with whatever the test says (it reads the state from the opened URL).</summary>
sealed class FakeLoopback(FakeBrowser browser) : ILoopbackFactory
{
    public FakeBrowser Browser { get; } = browser;
    public int Started { get; private set; }
    public Func<string, IReadOnlyDictionary<string, string>> Reply { get; set; } = state => new Dictionary<string, string> { ["code"] = "the-code", ["state"] = state };
    public ILoopbackReceiver Start() { Started++; return new Receiver(this); }

    sealed class Receiver(FakeLoopback owner) : ILoopbackReceiver
    {
        public string RedirectUri => "http://127.0.0.1:54321/";
        public Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(CancellationToken cancel)
        {
            var url = new Uri(owner.Browser.Opened.Last());
            var state = System.Web.HttpUtility.ParseQueryString(url.Query)["state"]!;
            return Task.FromResult(owner.Reply(state));
        }
        public void Dispose() { }
    }
}

/// <summary>A fake API with in-memory calendars and events, for the source and the store.</summary>
sealed class FakeApi : ICloudCalendarApi
{
    public Dictionary<CloudProvider, List<CloudCalendarInfo>> Calendars { get; } = new();
    public Dictionary<string, List<CalendarEvent>> Events { get; } = new();
    public Dictionary<string, List<CloudMarkedEvent>> Marked { get; } = new();
    public List<string> Log { get; } = new();
    public CloudCalendarException? FailEvents { get; set; }
    int next;

    public Task<IReadOnlyList<CloudCalendarInfo>> ListCalendarsAsync(CloudProvider provider, string token, CancellationToken cancel)
        => Task.FromResult<IReadOnlyList<CloudCalendarInfo>>(Calendars.TryGetValue(provider, out var l) ? l.ToList() : new());

    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(CloudCalendarInfo calendar, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, string token, CancellationToken cancel)
    {
        if (FailEvents is not null) throw FailEvents;
        return Task.FromResult<IReadOnlyList<CalendarEvent>>(Events.TryGetValue(calendar.Id, out var l) ? l.Where(e => e.Start < to && e.End > from).ToList() : new());
    }

    public Task<IReadOnlyList<CloudMarkedEvent>> ListMarkedEventsAsync(CloudProvider provider, string calendarId, DateTimeOffset from, DateTimeOffset to, string token, CancellationToken cancel)
        => Task.FromResult<IReadOnlyList<CloudMarkedEvent>>(Marked.TryGetValue(provider.Key() + ":" + calendarId, out var l) ? l.Where(e => e.Start < to && e.End > from).ToList() : new());

    public Task<CloudMarkedEvent?> GetMarkedEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
        => Task.FromResult(Marked.TryGetValue(provider.Key() + ":" + calendarId, out var l) ? l.FirstOrDefault(e => e.Id == eventId) : null);

    public Task<CloudCreated> CreateEventAsync(CloudProvider provider, string calendarId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        var id = "ev" + (++next);
        Log.Add($"create {block.TaskId}");
        var key = provider.Key() + ":" + calendarId;
        if (!Marked.TryGetValue(key, out var l)) Marked[key] = l = new();
        var created = new DateTimeOffset(2026, 12, 1, 0, 0, next, TimeSpan.Zero);
        l.Add(new CloudMarkedEvent(id, block.TaskId, block.Title, block.Start, block.End, created));
        return Task.FromResult(new CloudCreated(id, created));
    }

    public Task UpdateEventAsync(CloudProvider provider, string calendarId, string eventId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        Log.Add($"update {block.TaskId}");
        var l = Marked[provider.Key() + ":" + calendarId];
        var at = l.FindIndex(e => e.Id == eventId);
        l[at] = l[at] with { Title = block.Title, Start = block.Start, End = block.End };
        return Task.CompletedTask;
    }

    public Task DeleteEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
    {
        Log.Add("delete " + eventId);
        Marked.GetValueOrDefault(provider.Key() + ":" + calendarId)?.RemoveAll(e => e.Id == eventId);
        return Task.CompletedTask;
    }

    public Task<CloudCalendarInfo> CreateCalendarAsync(CloudProvider provider, string title, string token, CancellationToken cancel)
    {
        Log.Add("calendar " + title);
        var made = new CloudCalendarInfo(provider, "made-" + title, title, null, false, true);
        Calendars[provider].Add(made);
        return Task.FromResult(made);
    }
}

static class Fixtures
{
    public static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    /// <summary>Saturday 12 December 2026, 10:00 in Copenhagen.</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.FromHours(1));

    public static DateTimeOffset At(string day, string time) => PlannerClock.WallPreserving(DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), int.Parse(time[..2]), int.Parse(time[3..]), Cph);

    public static JsonObject Tk(string id, string title, string? day, string? time, int? minutes, bool done = false)
    {
        var t = new JsonObject { ["id"] = id, ["title"] = title, ["completed"] = done };
        if (day is not null) t["due_date"] = day;
        if (time is not null) t["due_time"] = time;
        if (minutes is not null) t["duration_minutes"] = minutes;
        return t;
    }

    public static CloudClient Client(CloudProvider p) => new(p == CloudProvider.Google ? "test-google-client.apps.invalid" : "00000000-test-client", p == CloudProvider.Google ? "test-secret" : null);

    public static string TokenJson(string access, string? refresh, string scope = "", int seconds = 3600)
        => new JsonObject { ["access_token"] = access, ["refresh_token"] = refresh, ["expires_in"] = seconds, ["scope"] = scope, ["token_type"] = "Bearer" }.ToJsonString();

    /// <summary>Accounts with fakes, already connected to the provider (read access, or write when asked).</summary>
    public sealed class Rig
    {
        public FakeHttp Http { get; } = new();
        public FakeApi Api { get; } = new();
        public FakeBrowser Browser { get; } = new();
        public FakeLoopback Loopback { get; }
        public MemorySecretVault Vault { get; } = new();
        public CloudAccounts Accounts { get; }
        public DateTimeOffset Clock { get; set; } = Now;
        public HashSet<CloudProvider> Configured { get; } = [CloudProvider.Google, CloudProvider.Microsoft];
        public string Granted { get; set; } = "";
        int tokens;

        public Rig()
        {
            Loopback = new FakeLoopback(Browser);
            Accounts = new CloudAccounts(Http, Api, Vault, p => Configured.Contains(p) ? Client(p) : null, Loopback, Browser, () => Clock);
            Http.Handler = r => r.Url.Contains("/token") ? FakeHttp.Json(TokenJson("access-" + (++tokens), "refresh-1", Granted)) : new CloudHttpResponse(404, "");
            Api.Calendars[CloudProvider.Google] = [new(CloudProvider.Google, "me@example.invalid", "me@example.invalid", "#3B82F6", true, true, "me@example.invalid"), new(CloudProvider.Google, "team", "Team", null, false, true), new(CloudProvider.Google, "holidays", "Holidays", null, false, false)];
            Api.Calendars[CloudProvider.Microsoft] = [new(CloudProvider.Microsoft, "ms-default", "Calendar", "#10B981", true, true, "pat@example.invalid"), new(CloudProvider.Microsoft, "ms-shared", "Shared", null, false, false)];
        }

        public async Task<CloudAccount> Connect(CloudProvider p, bool write = false)
        {
            Granted = write ? string.Join(' ', p.WriteScopes()) : string.Join(' ', p.ReadScopes());
            return await Accounts.ConnectAsync(p, write);
        }
    }
}
