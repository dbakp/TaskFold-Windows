using System.Net;
using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests.Calendars;

/// <summary>Subscriptions, the fetcher (on a fake transport), the cache, the source, the hub and the planner rules. No network, no real files outside a temp folder.</summary>
public class CalendarSourceTests : IDisposable
{
    static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    readonly string dir = Path.Combine(Path.GetTempPath(), "taskfold-cal-tests-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(dir, true); } catch (IOException) { } }

    static DateTimeOffset At(string date, string time = "00:00") =>
        PlannerClock.WallPreserving(DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), int.Parse(time[..2]), int.Parse(time[3..]), Cph);

    const string Weekly = "BEGIN:VCALENDAR\r\nX-WR-CALNAME:Team\r\nBEGIN:VEVENT\r\nUID:t1\r\nSUMMARY:Team sync\r\nDTSTART;TZID=Europe/Copenhagen:20261207T100000\r\nDTEND;TZID=Europe/Copenhagen:20261207T110000\r\nRRULE:FREQ=WEEKLY\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    sealed class FakeFetcher : IIcsFetcher
    {
        public Queue<IcsFetchResult> Results = new();
        public List<(string? ETag, string? Modified)> Seen = new();
        public Task<IcsFetchResult> FetchAsync(CalendarSubscription subscription, string? etag, string? lastModified, CancellationToken cancel)
        {
            Seen.Add((etag, lastModified));
            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar could not be reached."));
        }
    }

    static CalendarSubscription Sub(string id = "s1", string location = "https://calendar.example.com/private/abc/basic.ics", string name = "Team") => new(id, name, location);

    // ---- Subscriptions ----

    [Theory]
    [InlineData("webcal://calendar.example.com/a.ics", "https://calendar.example.com/a.ics")]
    [InlineData("webcals://calendar.example.com/a.ics", "https://calendar.example.com/a.ics")]
    [InlineData("  https://calendar.example.com/a.ics ", "https://calendar.example.com/a.ics")]
    [InlineData("http://calendar.example.com/a.ics", "http://calendar.example.com/a.ics")]
    public void AddressesAreNormalised(string input, string expected) => Assert.Equal(expected, CalendarSubscriptions.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://calendar.example.com/a.ics")]
    [InlineData("calendar.ics")]
    [InlineData("https://user:pass@calendar.example.com/a.ics")]
    [InlineData("javascript:alert(1)")]
    public void BadAddressesAreRefused(string input) => Assert.Null(CalendarSubscriptions.Normalize(input));

    [Fact]
    public void AbsoluteFilePathsAndFileUrlsAreAccepted()
    {
        var path = Path.Combine(Path.GetTempPath(), "work.ics");
        Assert.Equal(path, CalendarSubscriptions.Normalize(path));
        Assert.Equal(path, CalendarSubscriptions.Normalize(new Uri(path).AbsoluteUri));
        Assert.True(new CalendarSubscription("f", "Work", path).IsFile);
    }

    [Fact]
    public void DescribeNeverShowsThePathOrQuery()
    {
        var sub = Sub(location: "https://calendar.example.com/private/SECRETTOKEN/basic.ics?key=SECRETKEY");
        Assert.Equal("calendar.example.com", sub.Describe());
        Assert.DoesNotContain("SECRET", sub.ToString());
    }

    [Fact]
    public void StoredListRoundTripsAndDropsBadEntries()
    {
        var list = new List<CalendarSubscription> { Sub("a", name: "Team") with { Color = "#3B82F6" }, Sub("b", "https://calendar.example.com/b.ics", "Other") with { Visible = false } };
        var json = JsonNode.Parse(CalendarSubscriptions.ToJson(list).ToJsonString());
        var back = CalendarSubscriptions.FromJson(json);
        Assert.Equal(list, back);
        var broken = JsonNode.Parse("""[{"id":"x","location":"not a url"},{"id":"a","location":"https://calendar.example.com/a.ics"},{"id":"a","location":"https://calendar.example.com/dupe.ics"},{"name":"no id","location":"https://calendar.example.com/c.ics"}]""");
        Assert.Equal(["a"], CalendarSubscriptions.FromJson(broken).Select(s => s.Id));
        Assert.Empty(CalendarSubscriptions.FromJson(null));
    }

    [Fact]
    public void NextColorSkipsColoursInUse()
    {
        var first = CalendarSubscriptions.Palette[0];
        Assert.Equal(CalendarSubscriptions.Palette[1], CalendarSubscriptions.NextColor([Sub() with { Color = first }]));
        Assert.Contains(CalendarSubscriptions.DefaultColor("any"), CalendarSubscriptions.Palette);
    }

    // ---- Fetcher on a fake transport ----

    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) { Requests.Add(request); return Task.FromResult(respond(request)); }
    }

    static HttpResponseMessage Ok(string text, string? etag = "\"v1\"")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) };
        if (etag is not null) r.Headers.TryAddWithoutValidation("ETag", etag);
        r.Content.Headers.LastModified = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        return r;
    }

    [Fact]
    public async Task FetcherSendsValidatorsAndReadsTheValidatorsBack()
    {
        var handler = new Handler(_ => Ok(Weekly));
        var fetcher = new IcsFetcher(handler);
        var first = await fetcher.FetchAsync(Sub(), null, null, default);
        Assert.Equal(IcsFetchOutcome.Updated, first.Outcome);
        Assert.Equal("\"v1\"", first.ETag);
        Assert.NotNull(first.LastModified);
        Assert.False(handler.Requests[0].Headers.Contains("If-None-Match"));

        await fetcher.FetchAsync(Sub(), first.ETag, first.LastModified, default);
        Assert.Equal("\"v1\"", handler.Requests[1].Headers.GetValues("If-None-Match").Single());
        Assert.Equal(first.LastModified, handler.Requests[1].Headers.GetValues("If-Modified-Since").Single());
    }

    [Fact]
    public async Task FetcherTreatsNotModifiedAsUnchanged()
    {
        var fetcher = new IcsFetcher(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotModified)));
        var result = await fetcher.FetchAsync(Sub(), "\"v1\"", null, default);
        Assert.Equal(IcsFetchOutcome.NotModified, result.Outcome);
        Assert.Equal("\"v1\"", result.ETag);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FetcherFailureNeverContainsTheAddress(HttpStatusCode status)
    {
        var fetcher = new IcsFetcher(new Handler(_ => new HttpResponseMessage(status)));
        var result = await fetcher.FetchAsync(Sub(location: "https://calendar.example.com/private/SECRETTOKEN/basic.ics"), null, null, default);
        Assert.Equal(IcsFetchOutcome.Failed, result.Outcome);
        Assert.DoesNotContain("SECRET", result.Problem);
        Assert.DoesNotContain("example.com", result.Problem);
    }

    [Fact]
    public async Task FetcherRefusesNonCalendarsAndTransportErrors()
    {
        var html = await new IcsFetcher(new Handler(_ => Ok("<html>Sign in</html>"))).FetchAsync(Sub(), null, null, default);
        Assert.Equal(IcsFetchOutcome.Failed, html.Outcome);
        var broken = await new IcsFetcher(new Handler(_ => throw new HttpRequestException("connection to calendar.example.com/private/SECRETTOKEN failed"))).FetchAsync(Sub(), null, null, default);
        Assert.Equal(IcsFetchOutcome.Failed, broken.Outcome);
        Assert.DoesNotContain("SECRET", broken.Problem);
    }

    [Fact]
    public async Task FetcherReadsALocalFile()
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "mine.ics");
        await File.WriteAllTextAsync(path, Weekly);
        var ok = await new IcsFetcher(new Handler(_ => throw new InvalidOperationException("no network"))).FetchAsync(new CalendarSubscription("f", "Mine", path), null, null, default);
        Assert.Equal(IcsFetchOutcome.Updated, ok.Outcome);
        var missing = await new IcsFetcher().FetchAsync(new CalendarSubscription("g", "Gone", Path.Combine(dir, "nope.ics")), null, null, default);
        Assert.Equal(IcsFetchOutcome.Failed, missing.Outcome);
    }

    // ---- Source ----

    IcsCalendarSource Source(FakeFetcher fetcher, Func<DateTimeOffset>? clock = null) => new(fetcher, dir, () => Cph, clock ?? (() => At("2026-12-07", "08:00")));

    [Fact]
    public async Task RefreshLoadsEventsAndRemembersValidators()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly, "\"v1\"", "Tue, 01 Dec 2026 08:00:00 GMT"));
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.NotModified, ETag: "\"v1\""));
        var source = Source(fetcher);
        source.SetSubscriptions([Sub()]);
        Assert.Empty(source.EventsIn(At("2026-12-07"), At("2026-12-08")));
        await source.RefreshAsync();
        var events = source.EventsIn(At("2026-12-07"), At("2026-12-22"));
        Assert.Equal(3, events.Count);
        Assert.Equal("Team sync", events[0].Title);
        Assert.Equal(CalendarSourceState.Ready, source.Status.State);

        await source.RefreshAsync();
        Assert.Equal(("\"v1\"", "Tue, 01 Dec 2026 08:00:00 GMT"), fetcher.Seen[1]);
        Assert.Equal(3, source.EventsIn(At("2026-12-07"), At("2026-12-22")).Count);
    }

    [Fact]
    public async Task FailedRefreshKeepsTheLastGoodDataAndSaysSo()
    {
        var now = At("2026-12-07", "08:00");
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly));
        var source = Source(fetcher, () => now);
        source.SetSubscriptions([Sub()]);
        await source.RefreshAsync();
        now = now.AddHours(3);
        await source.RefreshAsync();   // the fake now answers with a failure
        Assert.Equal(CalendarSourceState.Failed, source.Status.State);
        Assert.Equal(At("2026-12-07", "08:00"), source.Status.LastUpdated);
        Assert.Single(source.EventsIn(At("2026-12-07"), At("2026-12-08")));
        Assert.Equal("Couldn't refresh · updated 3 h ago", source.Status.Text(now));
        Assert.Equal(CalendarSourceState.Failed, source.StatusOf("s1").State);
    }

    [Fact]
    public async Task UnreadableTextIsAFailureNotAnException()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n"));
        var source = Source(fetcher);
        source.SetSubscriptions([Sub()]);
        await source.RefreshAsync();
        Assert.Empty(source.EventsIn(At("2026-12-07"), At("2026-12-08")));
        Assert.Equal(CalendarSourceState.Ready, source.Status.State);   // an empty calendar is a valid calendar
    }

    [Fact]
    public async Task CacheIsLoadedAtTheNextStartBeforeAnyNetworkAnswer()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly, "\"v9\"", null));
        var first = Source(fetcher);
        first.SetSubscriptions([Sub()]);
        await first.RefreshAsync();

        var second = Source(new FakeFetcher());
        second.SetSubscriptions([Sub()]);
        Assert.Equal(3, second.EventsIn(At("2026-12-07"), At("2026-12-22")).Count);
        Assert.Equal(CalendarSourceState.Ready, second.Status.State);
        Assert.NotNull(second.Status.LastUpdated);
        // The cache is named by subscription id; nothing in it holds the address.
        Assert.All(Directory.GetFiles(dir), f => Assert.DoesNotContain("example.com", Path.GetFileName(f)));
        Assert.All(Directory.GetFiles(dir, "*.json"), f => Assert.DoesNotContain("example.com", File.ReadAllText(f)));
    }

    [Fact]
    public async Task RemovingASubscriptionRemovesItsCacheAndEvents()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly));
        var source = Source(fetcher);
        source.SetSubscriptions([Sub()]);
        await source.RefreshAsync();
        Assert.NotEmpty(Directory.GetFiles(dir));
        source.SetSubscriptions([]);
        Assert.Empty(Directory.GetFiles(dir));
        Assert.Empty(source.EventsIn(At("2026-12-07"), At("2026-12-22")));
        Assert.Empty(source.Calendars);
    }

    [Fact]
    public async Task HiddenSubscriptionContributesNothingAndColourComesFromTheSubscription()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly));
        var source = Source(fetcher);
        source.SetSubscriptions([Sub() with { Color = "#10B981" }]);
        await source.RefreshAsync();
        Assert.Equal("#10B981", source.EventsIn(At("2026-12-07"), At("2026-12-08"))[0].Color);
        Assert.Equal("#10B981", source.Calendars[0].Color);
        source.SetSubscriptions([Sub() with { Color = "#10B981", Visible = false }]);
        Assert.Empty(source.EventsIn(At("2026-12-07"), At("2026-12-08")));
    }

    [Fact]
    public async Task ChangedAddressDropsTheOldData()
    {
        var fetcher = new FakeFetcher();
        fetcher.Results.Enqueue(new IcsFetchResult(IcsFetchOutcome.Updated, Weekly, "\"v1\"", null));
        var source = Source(fetcher);
        source.SetSubscriptions([Sub()]);
        await source.RefreshAsync();
        source.SetSubscriptions([Sub(location: "https://calendar.example.com/other.ics")]);
        Assert.Empty(source.EventsIn(At("2026-12-07"), At("2026-12-22")));
        await source.RefreshAsync();
        Assert.Null(fetcher.Seen[^1].ETag);   // validators of the old address are never sent to the new one
    }

    [Fact]
    public void StatusText()
    {
        var now = At("2026-12-07", "12:00");
        Assert.Equal("Not updated yet", new CalendarSourceStatus().Text(now));
        Assert.Equal("Updated just now", new CalendarSourceStatus(CalendarSourceState.Ready, now).Text(now));
        Assert.Equal("Updated 5 min ago", new CalendarSourceStatus(CalendarSourceState.Ready, now.AddMinutes(-5)).Text(now));
        Assert.Equal("Updated 2 days ago", new CalendarSourceStatus(CalendarSourceState.Ready, now.AddDays(-2)).Text(now));
        Assert.Equal("Couldn't refresh", new CalendarSourceStatus(CalendarSourceState.Failed).Text(now));
        Assert.Equal("Updating… · updated 1 h ago", new CalendarSourceStatus(CalendarSourceState.Refreshing, now.AddHours(-1)).Text(now));
    }

    // ---- The planner's rules (ported from the Mac) ----

    static CalendarEvent Event(string id, string from, string to, string day = "2026-12-07", string title = "Design review", bool allDay = false, bool busy = true, bool priv = false, bool cancelled = false, bool declined = false)
        => new(id, "cal", "Work", title, At(day, from), At(day, to), allDay, "#3B82F6", busy, priv, cancelled, declined);

    [Fact]
    public void FreeCancelledDeclinedAndEmptyEventsNeverCount()
    {
        var events = new[]
        {
            Event("busy", "10:00", "11:00"), Event("free", "11:00", "12:00", busy: false), Event("cancelled", "12:00", "13:00", cancelled: true),
            Event("declined", "13:00", "14:00", declined: true), Event("empty", "14:00", "14:00"),
        };
        Assert.Equal(["busy"], CalendarBusyRules.ToPlannerEvents(events, true).Select(e => e.Id));
    }

    [Fact]
    public void TitlesReadBusyUnlessShownAndPrivateAlwaysReadsBusy()
    {
        var events = new[] { Event("a", "10:00", "11:00"), Event("b", "11:00", "12:00", title: "Dentist", priv: true), Event("c", "12:00", "13:00", title: "  ") };
        Assert.All(CalendarBusyRules.ToPlannerEvents(events, false), e => Assert.Equal("Busy", e.Title));
        Assert.Equal(["Design review", "Busy", "Busy"], CalendarBusyRules.ToPlannerEvents(events, true).Select(e => e.Title));
    }

    [Fact]
    public void EventsAreDeduplicatedOrderedAndCarryColourAndCalendarName()
    {
        var events = new[] { Event("z", "15:00", "16:00"), Event("a", "09:00", "10:00"), Event("a", "09:00", "10:00"), Event("b", "09:00", "10:00") };
        var planner = CalendarBusyRules.ToPlannerEvents(events, true);
        Assert.Equal(["a", "b", "z"], planner.Select(e => e.Id));
        Assert.Equal("#3B82F6", planner[0].Color);
        Assert.Equal("Work", planner[0].Source);
    }

    [Fact]
    public void BusyEventsReduceFreeTimeAndOverlapsAreCountedOnce()
    {
        var events = CalendarBusyRules.ToPlannerEvents([Event("a", "10:00", "11:00"), Event("b", "10:30", "12:00"), Event("free", "14:00", "16:00", busy: false)], true);
        var capacity = TaskPlanner.Capacity(new List<System.Text.Json.Nodes.JsonObject>(), events, new DateOnly(2026, 12, 7), new WorkingHours(540, 1020, [1, 2, 3, 4, 5, 6, 7]), Cph);
        Assert.Equal(120, capacity.BusyMinutes);          // 10:00 to 12:00, not 150
        Assert.Equal(480, capacity.WorkingMinutes);
    }

    [Fact]
    public void AnAllDayEventThatIsBusyFillsTheWorkingDayAndAFreeOneDoesNot()
    {
        var busyDay = CalendarBusyRules.ToPlannerEvents([Event("ooo", "00:00", "23:59", allDay: true)], true);
        var hours = new WorkingHours(540, 1020, [1, 2, 3, 4, 5, 6, 7]);
        Assert.Equal(480, TaskPlanner.Capacity(new List<System.Text.Json.Nodes.JsonObject>(), busyDay, new DateOnly(2026, 12, 7), hours, Cph).BusyMinutes);
        Assert.Empty(CalendarBusyRules.ToPlannerEvents([Event("birthday", "00:00", "23:59", allDay: true, busy: false)], true));
    }

    // ---- The hub ----

    [Fact]
    public void HubAppliesPrivacyChoicesAndTheMasterSwitch()
    {
        var hub = new CalendarEventsHub();
        hub.Add(new FixedCalendarSource("fixed", [new CalendarInfo("cal", "Work", "Fixture")], [Event("a", "10:00", "11:00")]));
        var day = new DateOnly(2026, 12, 7);
        Assert.True(hub.AnyConnected);
        Assert.Equal("Busy", hub.PlannerEventsOn(day, Cph).Single().Title);
        hub.Configure(countAsBusy: true, showTitles: true);
        Assert.Equal("Design review", hub.PlannerEventsOn(day, Cph).Single().Title);
        hub.Configure(countAsBusy: false, showTitles: true);
        Assert.Empty(hub.PlannerEventsOn(day, Cph));
        Assert.False(hub.AnyConnected);
    }

    [Fact]
    public void HubReadsDaysAndTheEightDayCapacityWindow()
    {
        var hub = new CalendarEventsHub();
        hub.Add(new FixedCalendarSource("fixed", [new CalendarInfo("cal", "Work", "Fixture")],
            [Event("today", "10:00", "11:00"), Event("day7", "10:00", "11:00", day: "2026-12-14"), Event("day8", "10:00", "11:00", day: "2026-12-15")]));
        var today = new DateOnly(2026, 12, 7);
        Assert.Equal(["today"], hub.PlannerEventsOn(today, Cph).Select(e => e.Id));
        Assert.Equal(["today", "day7"], hub.CapacityWindow(today, Cph).Select(e => e.Id));   // today and the next seven days
    }

    [Fact]
    public void HubRaisesChangedForSourceChangesAndRelaysThem()
    {
        var hub = new CalendarEventsHub(); var count = 0; hub.Changed += () => count++;
        var source = new IcsCalendarSource(new FakeFetcher(), null, () => Cph);
        hub.Add(source);
        var added = count;
        source.SetSubscriptions([Sub()]);
        Assert.True(count > added);
        Assert.Single(hub.Sources);
        hub.Add(new FixedCalendarSource("ics", [], []));   // same id replaces
        Assert.Single(hub.Sources);
    }

}
