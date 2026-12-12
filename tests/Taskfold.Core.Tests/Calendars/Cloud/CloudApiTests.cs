using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;
using static Taskfold.Core.Tests.Calendars.Cloud.Fixtures;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>The Google and Microsoft Graph calendar calls: requests, paging, decoding and the planner rules. A fake transport answers; no network.</summary>
public class CloudApiTests
{
    static CloudCalendarInfo G(string id = "me@example.invalid") => new(CloudProvider.Google, id, "Work", "#3B82F6", true, true);
    static CloudCalendarInfo M(string id = "AAMk=") => new(CloudProvider.Microsoft, id, "Calendar", "#10B981", true, true);

    static (CloudCalendarApi Api, FakeHttp Http) Make(Func<CloudHttpRequest, CloudHttpResponse> handler)
    {
        var http = new FakeHttp { Handler = handler };
        return (new CloudCalendarApi(http), http);
    }

    // ---- Calendars ----

    [Fact]
    public async Task GoogleCalendarListIsReadAndTheAccountIsNamedByItsDefaultCalendar()
    {
        var (api, http) = Make(_ => FakeHttp.Json("""
            {"items":[{"id":"me@example.invalid","summary":"me@example.invalid","primary":true,"accessRole":"owner","backgroundColor":"#9fe1e7"},
                      {"id":"team","summary":"Team","summaryOverride":"My team","accessRole":"writer"},
                      {"id":"hol","summary":"Holidays","accessRole":"reader"},
                      {"id":"gone","summary":"Old","deleted":true,"accessRole":"owner"}]}
            """));
        var list = await api.ListCalendarsAsync(CloudProvider.Google, "tok", default);
        Assert.Equal(new[] { "me@example.invalid", "My team", "Holidays" }.Order(), list.Select(c => c.Title).Order());
        Assert.True(list.Single(c => c.RemoteId == "me@example.invalid").Primary);
        Assert.Equal(["me@example.invalid", "team"], list.Where(c => c.Writable).Select(c => c.RemoteId).Order());
        Assert.Equal("me@example.invalid", CloudCalendarApi.AccountLabel(list));
        var request = http.Requests.Single();
        Assert.Equal("Bearer tok", request.Headers!["Authorization"]);
        Assert.StartsWith("https://www.googleapis.com/calendar/v3/users/me/calendarList?", request.Url);
    }

    [Fact]
    public async Task GraphCalendarListIsReadAndCanEditMeansWritable()
    {
        var (api, http) = Make(_ => FakeHttp.Json("""
            {"value":[{"id":"AAA=","name":"Calendar","hexColor":"#0078d4","isDefaultCalendar":true,"canEdit":true,"owner":{"name":"Pat Example","address":"pat@example.invalid"}},
                      {"id":"BBB=","name":"Birthdays","hexColor":"","isDefaultCalendar":false,"canEdit":false,"owner":{"name":"Pat","address":"pat@example.invalid"}}]}
            """));
        var list = await api.ListCalendarsAsync(CloudProvider.Microsoft, "tok", default);
        Assert.Equal("pat@example.invalid", CloudCalendarApi.AccountLabel(list));
        Assert.True(list.Single(c => c.RemoteId == "AAA=").Writable); Assert.False(list.Single(c => c.RemoteId == "BBB=").Writable);
        Assert.Null(list.Single(c => c.RemoteId == "BBB=").Color);
        Assert.StartsWith("https://graph.microsoft.com/v1.0/me/calendars?", http.Requests.Single().Url);
        Assert.Equal("microsoft:AAA=", list.Single(c => c.Primary).Id);
    }

    // ---- Events: the planner rules ----

    static readonly TimeZoneInfo Zone = Cph;

    [Fact]
    public void GoogleEventsFollowThePlannerRules()
    {
        CalendarEvent? D(string json) => CloudCalendarApi.DecodeEvent(G(), (JsonObject)JsonNode.Parse(json)!, Zone);
        var timed = D("""{"id":"e1","summary":" Design review ","start":{"dateTime":"2026-12-14T10:00:00+01:00"},"end":{"dateTime":"2026-12-14T11:00:00+01:00"}}""")!;
        Assert.Equal("Design review", timed.Title); Assert.Equal(At("2026-12-14", "10:00"), timed.Start); Assert.False(timed.AllDay); Assert.True(timed.Busy);
        Assert.Equal("google:me@example.invalid", timed.CalendarId); Assert.Equal("#3B82F6", timed.Color);
        var allDay = D("""{"id":"e2","summary":"Offsite","start":{"date":"2026-12-15"},"end":{"date":"2026-12-16"}}""")!;
        Assert.True(allDay.AllDay); Assert.Equal(At("2026-12-15", "00:00"), allDay.Start); Assert.Equal(At("2026-12-16", "00:00"), allDay.End);
        Assert.False(D("""{"id":"e3","transparency":"transparent","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}""")!.Busy);
        Assert.True(D("""{"id":"e4","status":"cancelled","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}""")!.Cancelled);
        Assert.True(D("""{"id":"e5","attendees":[{"self":false,"responseStatus":"accepted"},{"self":true,"responseStatus":"declined"}],"start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}""")!.Declined);
        Assert.True(D("""{"id":"e6","visibility":"private","summary":"Dentist","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}""")!.Private);
        Assert.Null(D("""{"id":"e7","start":{"dateTime":"2026-12-14T11:00:00Z"},"end":{"dateTime":"2026-12-14T10:00:00Z"}}"""));   // ends before it starts
        Assert.Null(D("""{"id":"e8","start":{"date":"2026-12-14"},"end":{"dateTime":"2026-12-14T10:00:00Z"}}"""));                  // mixed
        Assert.Null(D("""{"summary":"No id","start":{"date":"2026-12-14"},"end":{"date":"2026-12-15"}}"""));
    }

    [Fact]
    public void GraphEventsFollowThePlannerRulesAndReadWallTimesInTheRequestedZone()
    {
        CalendarEvent? D(string json) => CloudCalendarApi.DecodeEvent(M(), (JsonObject)JsonNode.Parse(json)!, Zone);
        var timed = D($$$"""{"id":"AAA=","subject":"Planning","start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"{{{Zone.Id}}}"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"{{{Zone.Id}}}"}}""")!;
        Assert.Equal(At("2026-12-14", "09:30"), timed.Start); Assert.Equal(At("2026-12-14", "10:30"), timed.End);
        var utc = D("""{"id":"B","subject":"Call","start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!;
        Assert.Equal(At("2026-12-14", "10:30"), utc.Start);
        var allDay = D($$$"""{"id":"C","subject":"Holiday","isAllDay":true,"start":{"dateTime":"2026-12-24T00:00:00.0000000","timeZone":"{{{Zone.Id}}}"},"end":{"dateTime":"2026-12-25T00:00:00.0000000","timeZone":"{{{Zone.Id}}}"}}""")!;
        Assert.Equal(At("2026-12-24", "00:00"), allDay.Start); Assert.Equal(At("2026-12-25", "00:00"), allDay.End);
        Assert.False(D("""{"id":"D","showAs":"free","start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!.Busy);
        Assert.True(D("""{"id":"E","isCancelled":true,"start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!.Cancelled);
        Assert.True(D("""{"id":"F","responseStatus":{"response":"declined"},"start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!.Declined);
        Assert.True(D("""{"id":"G","sensitivity":"confidential","start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!.Private);
        Assert.True(D("""{"id":"H","type":"seriesMaster","start":{"dateTime":"2026-12-14T09:30:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T10:30:00.0000000","timeZone":"UTC"}}""")!.Cancelled);
    }

    [Fact]
    public void TaskfoldsOwnBlocksAreNeverReadAsBusyTimeWhateverTheirTitle()
    {
        var marker = CalendarBlocks.Marker("t1");
        var g = $$$"""{"id":"x","summary":"Weekly review","description":"{{{marker}}}","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}""";
        var m = $$$"""{"id":"y","subject":"Weekly review","bodyPreview":"{{{marker}}}","start":{"dateTime":"2026-12-14T10:00:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-14T11:00:00.0000000","timeZone":"UTC"}}""";
        Assert.Null(CloudCalendarApi.DecodeEvent(G(), (JsonObject)JsonNode.Parse(g)!, Zone));
        Assert.Null(CloudCalendarApi.DecodeEvent(M(), (JsonObject)JsonNode.Parse(m)!, Zone));
        // The same title without the marker is an ordinary meeting.
        Assert.NotNull(CloudCalendarApi.DecodeEvent(G(), (JsonObject)JsonNode.Parse(g.Replace(marker, "")) !, Zone));
    }

    [Fact]
    public async Task EventRequestsAreReadOnlyEscapedAndPageThroughTheService()
    {
        var calls = 0;
        var (api, http) = Make(r =>
        {
            calls++;
            return r.Url.Contains("pageToken=p2")
                ? FakeHttp.Json("""{"items":[{"id":"b","summary":"Two","start":{"dateTime":"2026-12-14T12:00:00Z"},"end":{"dateTime":"2026-12-14T13:00:00Z"}}]}""")
                : FakeHttp.Json("""{"items":[{"id":"a","summary":"One","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}],"nextPageToken":"p2"}""");
        });
        var events = await api.ListEventsAsync(G("a/b c@example.invalid"), Now.AddDays(-1), Now.AddDays(7), Zone, "tok", default);
        Assert.Equal(["One", "Two"], events.Select(e => e.Title)); Assert.Equal(2, calls);
        Assert.All(http.Requests, r => Assert.Equal("GET", r.Method));
        Assert.All(http.Requests, r => Assert.StartsWith("https://www.googleapis.com/calendar/v3/calendars/a%2Fb%20c%40example.invalid/events?", r.Url));
        Assert.Contains("singleEvents=true", http.Requests[0].Url);
    }

    [Fact]
    public async Task GraphEventsAskForTheDeviceZoneAndFollowOnlyLinksOnTheGraphHost()
    {
        var (api, http) = Make(r => r.Url.Contains("skiptoken")
            ? FakeHttp.Json("""{"value":[]}""")
            : FakeHttp.Json("""{"value":[],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/calendars/AAMk%3D/calendarView?skiptoken=1"}"""));
        await api.ListEventsAsync(M(), Now.AddDays(-1), Now.AddDays(7), Zone, "tok", default);
        Assert.Equal(2, http.Requests.Count);
        Assert.Contains(Zone.Id, http.Requests[0].Headers!["Prefer"]);
        Assert.StartsWith("https://graph.microsoft.com/v1.0/me/calendars/AAMk%3D/calendarView?", http.Requests[0].Url);

        var (evil, evilHttp) = Make(_ => FakeHttp.Json("""{"value":[],"@odata.nextLink":"https://evil.example/v1.0/me/calendars/AAMk%3D/calendarView?x=1"}"""));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => evil.ListEventsAsync(M(), Now.AddDays(-1), Now.AddDays(7), Zone, "tok", default));
        Assert.Equal(CloudFailure.InvalidResponse, e.Kind); Assert.Single(evilHttp.Requests); // the token never went to the other host
    }

    [Theory]
    [InlineData("https://graph.microsoft.com/v1.0/me/calendars/a/calendarView?s=1", true)]
    [InlineData("http://graph.microsoft.com/v1.0/me/calendars/a/calendarView?s=1", false)]
    [InlineData("https://graph.microsoft.com.evil.example/v1.0/me/calendars/a/calendarView?s=1", false)]
    [InlineData("https://user:pw@graph.microsoft.com/v1.0/me/calendars/a/calendarView?s=1", false)]
    [InlineData("https://graph.microsoft.com:8443/v1.0/me/calendars/a/calendarView?s=1", false)]
    [InlineData("https://graph.microsoft.com/v1.0/me/messages?s=1", false)]
    public void PagingLinksMustStayOnTheApiHostAndPath(string next, bool ok)
        => Assert.Equal(ok, CloudCalendarApi.ValidContinuation(next, new Uri("https://graph.microsoft.com/v1.0/me/calendars/a/calendarView?x=1"), CloudProvider.Microsoft));

    [Theory]
    [InlineData(401, CloudFailure.SignIn)]
    [InlineData(403, CloudFailure.Permission)]
    [InlineData(404, CloudFailure.NotFound)]
    [InlineData(429, CloudFailure.Throttled)]
    [InlineData(500, CloudFailure.Unavailable)]
    public async Task StatusCodesBecomeFailures(int status, CloudFailure expected)
    {
        var (api, _) = Make(_ => new CloudHttpResponse(status, "{}"));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => api.ListCalendarsAsync(CloudProvider.Google, "tok", default));
        Assert.Equal(expected, e.Kind);
        Assert.DoesNotContain("tok", e.Message);
    }

    [Fact]
    public async Task ATokenWithControlCharactersIsNeverSent()
    {
        var (api, http) = Make(_ => FakeHttp.Json("{}"));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => api.ListCalendarsAsync(CloudProvider.Google, "a\r\nX-Evil: 1", default));
        Assert.Equal(CloudFailure.SignIn, e.Kind); Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task TooManyEventsIsRefusedInsteadOfLoadedHalfway()
    {
        var items = string.Join(',', Enumerable.Range(0, 100).Select(i => $$$"""{"id":"e{{{i}}}","start":{"dateTime":"2026-12-14T10:00:00Z"},"end":{"dateTime":"2026-12-14T11:00:00Z"}}"""));
        var (api, _) = Make(_ => FakeHttp.Json("{\"items\":[" + items + "],\"nextPageToken\":\"more\"}"));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => api.ListEventsAsync(G(), Now.AddDays(-1), Now.AddDays(7), Zone, "tok", default));
        Assert.Equal(CloudFailure.TooMany, e.Kind);
    }

    // ---- Time blocks: marked events and writes ----

    [Fact]
    public async Task MarkedEventsAreRecognisedByTheirMarkerOnly()
    {
        var marker = CalendarBlocks.Marker("task-1");
        var (api, http) = Make(_ => FakeHttp.Json($$$"""
            {"items":[{"id":"a","summary":"Write report","description":"{{{marker}}}","created":"2026-12-10T08:00:00.000Z","start":{"dateTime":"2026-12-14T09:00:00Z"},"end":{"dateTime":"2026-12-14T10:00:00Z"}},
                      {"id":"b","summary":"Write report","description":"just a meeting","start":{"dateTime":"2026-12-14T09:00:00Z"},"end":{"dateTime":"2026-12-14T10:00:00Z"}}]}
            """));
        var found = await api.ListMarkedEventsAsync(CloudProvider.Google, "cal", Now, Now.AddDays(14), "tok", default);
        var one = Assert.Single(found);
        Assert.Equal(("a", "task-1", "Write report"), (one.Id, one.TaskId, one.Title)); Assert.Equal(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero), one.Created);
        Assert.Contains("fields=", http.Requests[0].Url);
    }

    [Fact]
    public async Task GraphCreateWritesTheTitleTheTimesInUtcAndOnlyTheMarkerInTheNotes()
    {
        var (api, http) = Make(_ => FakeHttp.Json("""{"id":"new-1","createdDateTime":"2026-12-12T09:00:00Z"}""", 201));
        var made = await api.CreateEventAsync(CloudProvider.Microsoft, "AAMk=", new CloudEventWrite("task-1", "Write report", At("2026-12-14", "09:00"), At("2026-12-14", "10:00")), "tok", default);
        Assert.Equal("new-1", made.Id);
        var r = http.Requests.Single();
        Assert.Equal("POST", r.Method); Assert.Equal("https://graph.microsoft.com/v1.0/me/calendars/AAMk%3D/events", r.Url);
        var body = (JsonObject)JsonNode.Parse(r.Body!)!;
        Assert.Equal("Write report", (string?)body["subject"]);
        Assert.Equal(CalendarBlocks.Marker("task-1"), (string?)body["body"]!["content"]);
        Assert.Equal("text", (string?)body["body"]!["contentType"]);
        Assert.StartsWith("2026-12-14T08:00:00", (string?)body["start"]!["dateTime"]); Assert.Equal("UTC", (string?)body["start"]!["timeZone"]);
        Assert.Equal(false, (bool?)body["isReminderOn"]);
        Assert.DoesNotContain("notes", r.Body!);
    }

    [Fact]
    public async Task GoogleCreateUpdateAndDeleteUseTheEventsEndpoint()
    {
        var (api, http) = Make(r => r.Method == "DELETE" ? new CloudHttpResponse(204, "") : FakeHttp.Json("""{"id":"g1","created":"2026-12-12T09:00:00.000Z"}"""));
        var block = new CloudEventWrite("task-1", "Write report", At("2026-12-14", "09:00"), At("2026-12-14", "10:00"));
        var made = await api.CreateEventAsync(CloudProvider.Google, "me@example.invalid", block, "tok", default);
        await api.UpdateEventAsync(CloudProvider.Google, "me@example.invalid", "g1", block with { Title = "New title" }, "tok", default);
        await api.DeleteEventAsync(CloudProvider.Google, "me@example.invalid", "g1", "tok", default);
        Assert.Equal("g1", made.Id);
        Assert.Equal(["POST", "PATCH", "DELETE"], http.Requests.Select(r => r.Method));
        Assert.Equal("https://www.googleapis.com/calendar/v3/calendars/me%40example.invalid/events/g1", http.Requests[1].Url);
        var created = (JsonObject)JsonNode.Parse(http.Requests[0].Body!)!;
        Assert.Equal("2026-12-14T08:00:00Z", (string?)created["start"]!["dateTime"]);
        Assert.Equal(CalendarBlocks.Marker("task-1"), (string?)created["description"]);
        Assert.Equal(false, (bool?)created["reminders"]!["useDefault"]);
    }

    [Fact]
    public async Task DeletingAnEventThatIsAlreadyGoneIsFine()
    {
        var (api, _) = Make(_ => new CloudHttpResponse(404, "{}"));
        await api.DeleteEventAsync(CloudProvider.Microsoft, "cal", "gone", "tok", default);
        var (api2, _) = Make(_ => new CloudHttpResponse(410, "{}"));
        await api2.DeleteEventAsync(CloudProvider.Google, "cal", "gone", "tok", default);
    }

    [Fact]
    public async Task ReadOnlyAccessSurfacesAsAPermissionFailureOnWrite()
    {
        var (api, _) = Make(_ => new CloudHttpResponse(403, "{}"));
        var e = await Assert.ThrowsAsync<CloudCalendarException>(() => api.CreateEventAsync(CloudProvider.Microsoft, "cal", new CloudEventWrite("t", "x", Now, Now.AddHours(1)), "tok", default));
        Assert.Equal(CloudFailure.Permission, e.Kind);
    }

    [Fact]
    public async Task OnlyOutlookCanCreateACalendarAndTheRequestIsAPost()
    {
        var (api, http) = Make(_ => FakeHttp.Json("""{"id":"new-cal","name":"Taskfold","canEdit":true,"isDefaultCalendar":false}""", 201));
        var made = await api.CreateCalendarAsync(CloudProvider.Microsoft, "Taskfold", "tok", default);
        Assert.Equal("microsoft:new-cal", made.Id); Assert.True(made.Writable);
        Assert.Equal("POST", http.Requests.Single().Method);
        await Assert.ThrowsAsync<CloudCalendarException>(() => api.CreateCalendarAsync(CloudProvider.Google, "Taskfold", "tok", default));
    }
}
