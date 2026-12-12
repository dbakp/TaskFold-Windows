using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>An offline stand-in for Google Calendar and Microsoft Graph with invented calendars and events. No network.</summary>
internal sealed class PreviewCloudApi : ICloudCalendarApi
{
    public Dictionary<string, List<CloudMarkedEvent>> Marked { get; } = new();
    int _next;

    public static CloudCalendarInfo Mine => new(CloudProvider.Google, "alex@example.invalid", "alex@example.invalid", "#3B82F6", true, true, "alex@example.invalid");

    public Task<IReadOnlyList<CloudCalendarInfo>> ListCalendarsAsync(CloudProvider provider, string token, CancellationToken cancel)
        => Task.FromResult<IReadOnlyList<CloudCalendarInfo>>(provider == CloudProvider.Google
            ? [Mine, new(CloudProvider.Google, "family", "Family", "#10B981", false, true), new(CloudProvider.Google, "holidays", "Holidays in Denmark", "#F59E0B", false, false)]
            : [new(CloudProvider.Microsoft, "default", "Calendar", "#8B5CF6", true, true, "sam@example.invalid"), new(CloudProvider.Microsoft, "birthdays", "Birthdays", null, false, false)]);

    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(CloudCalendarInfo calendar, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, string token, CancellationToken cancel)
    {
        var day = PlannerClock.StartOfDay(DateOnly.FromDateTime(DateTime.Now), zone);
        CalendarEvent E(string id, string title, int hour, int minutes) => new(calendar.Id + ":" + id, calendar.Id, calendar.Title, title, day.AddHours(hour), day.AddHours(hour).AddMinutes(minutes), Color: calendar.Color);
        return Task.FromResult<IReadOnlyList<CalendarEvent>>(calendar.RemoteId == "alex@example.invalid" ? [E("a", "Customer call", 10, 45), E("b", "Design review", 14, 60)] : []);
    }

    public Task<IReadOnlyList<CloudMarkedEvent>> ListMarkedEventsAsync(CloudProvider provider, string calendarId, DateTimeOffset from, DateTimeOffset to, string token, CancellationToken cancel)
        => Task.FromResult<IReadOnlyList<CloudMarkedEvent>>(Marked.TryGetValue(provider.Key() + ":" + calendarId, out var l) ? l.Where(e => e.Start < to && e.End > from).ToList() : new());

    public Task<CloudMarkedEvent?> GetMarkedEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
        => Task.FromResult(Marked.TryGetValue(provider.Key() + ":" + calendarId, out var l) ? l.FirstOrDefault(e => e.Id == eventId) : null);

    public Task<CloudCreated> CreateEventAsync(CloudProvider provider, string calendarId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        var key = provider.Key() + ":" + calendarId;
        if (!Marked.TryGetValue(key, out var l)) Marked[key] = l = new();
        var id = "pv" + (++_next);
        l.Add(new CloudMarkedEvent(id, block.TaskId, block.Title, block.Start, block.End, DateTimeOffset.UtcNow.AddSeconds(_next)));
        return Task.FromResult(new CloudCreated(id, null));
    }

    public Task UpdateEventAsync(CloudProvider provider, string calendarId, string eventId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        var l = Marked[provider.Key() + ":" + calendarId]; var at = l.FindIndex(e => e.Id == eventId);
        l[at] = l[at] with { Title = block.Title, Start = block.Start, End = block.End };
        return Task.CompletedTask;
    }

    public Task DeleteEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
    { Marked.GetValueOrDefault(provider.Key() + ":" + calendarId)?.RemoveAll(e => e.Id == eventId); return Task.CompletedTask; }

    public Task<CloudCalendarInfo> CreateCalendarAsync(CloudProvider provider, string title, string token, CancellationToken cancel)
        => Task.FromResult(new CloudCalendarInfo(provider, "taskfold", title, null, false, true));
}

/// <summary>Fakes for the browser, the loopback and the token endpoint: a sign-in completes at once and nothing leaves the process.</summary>
internal sealed class PreviewSignInKit : IBrowserLauncher, ILoopbackFactory, ICloudHttp
{
    readonly List<string> _opened = new();
    public IReadOnlyList<string> Opened => _opened;
    public string Granted { get; set; } = "";
    public void Open(string url) => _opened.Add(url);
    public ILoopbackReceiver Start() => new Receiver(this);

    public Task<CloudHttpResponse> SendAsync(CloudHttpRequest request, CancellationToken cancel)
        => Task.FromResult(new CloudHttpResponse(200, new System.Text.Json.Nodes.JsonObject { ["access_token"] = "preview-access", ["refresh_token"] = "preview-refresh", ["expires_in"] = 3600, ["scope"] = Granted }.ToJsonString()));

    sealed class Receiver(PreviewSignInKit kit) : ILoopbackReceiver
    {
        public string RedirectUri => "http://127.0.0.1:49152/";
        public Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(CancellationToken cancel)
        {
            var state = System.Web.HttpUtility.ParseQueryString(new Uri(kit._opened.Last()).Query)["state"]!;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["code"] = "preview-code", ["state"] = state });
        }
        public void Dispose() { }
    }
}

/// <summary>Preview screens and fixtures for the Google and Outlook calendars and the time-blocks section.</summary>
internal static class CloudCalendarPreviews
{
    /// <summary>
    /// Installs the cloud calendars with fakes on <paramref name="host"/>. <paramref name="configured"/> false leaves the build without client ids.
    /// </summary>
    public static (PreviewCloudApi Api, PreviewSignInKit Kit) Install(AppHost host, bool configured)
    {
        CalendarServices.Initialize(host, null, null);
        var api = new PreviewCloudApi(); var kit = new PreviewSignInKit();
        var seams = new CloudSeams(kit, api, new MemorySecretVault(), p => configured ? new CloudClient(p == CloudProvider.Google ? "preview-google-client.invalid" : "00000000-preview-client", "preview-secret") : null, kit, kit);
        CloudCalendarServices.Attach(host, CalendarServices.Hub, seams);
        return (api, kit);
    }

    /// <summary>Google signed in with write access, one calendar chosen for time blocks and the blocks written; Outlook not signed in.</summary>
    public static void Connected(AppHost host)
    {
        var (_, kit) = Install(host, true);
        var accounts = CloudCalendarServices.Accounts!;
        kit.Granted = string.Join(' ', CloudProvider.Google.WriteScopes());
        accounts.ConnectAsync(CloudProvider.Google, true).GetAwaiter().GetResult();
        CloudCalendarServices.Source!.RefreshAsync().GetAwaiter().GetResult();
        CloudCalendarServices.Source.SetSelected(CloudProvider.Google, "family", true);
        CloudCalendarServices.Source.RefreshAsync().GetAwaiter().GetResult();
        var blocks = CloudCalendarServices.Blocks!;
        blocks.Bind("preview-account");
        blocks.EnableAsync("google").GetAwaiter().GetResult();
        blocks.ChooseCalendarAsync("google:family").GetAwaiter().GetResult();
        blocks.SyncAsync(host.Rows("tasks").ToList()).GetAwaiter().GetResult();
    }

    static string Dir(string name) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId);

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Page(string name, Action<AppHost> setup) => () =>
        {
            var host = Fixtures.Host(Dir(name));
            Fixtures.AddPlanning(host);
            FeatureRegistry.Register();
            setup(host);
            var frame = new Avalonia.Controls.Border { Child = new Views.Settings.SettingsView(Views.Settings.SettingsTab.Calendars) };
            frame.Bind(Avalonia.Controls.Border.BackgroundProperty, Avalonia.Controls.ResourceNodeExtensions.GetResourceObservable(frame, "Ground"));
            return new Window { Width = 960, Height = 1180, Content = frame };
        };
        yield return ("settings-calendars-cloud-unset", Page("cloud-unset", h => Install(h, false)));
        yield return ("settings-calendars-cloud", Page("cloud-on", Connected));
    }
}
