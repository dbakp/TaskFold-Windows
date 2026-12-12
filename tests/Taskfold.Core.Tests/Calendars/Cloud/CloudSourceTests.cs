using Taskfold.Core;
using Xunit;
using static Taskfold.Core.Tests.Calendars.Cloud.Fixtures;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>The cloud source (per-calendar toggles, merging with the .ics source in the hub) and the block store over the fake API.</summary>
public class CloudSourceTests
{
    static CalendarEvent Ev(string cal, string id, string title, string day, string time, int minutes, string name = "Work")
    { var s = At(day, time); return new CalendarEvent($"{cal}:{id}", cal, name, title, s, s.AddMinutes(minutes), Color: "#3B82F6"); }

    static (CloudCalendarSource Source, Rig Rig, MemoryDeviceSettings Settings) Make()
    {
        var rig = new Rig(); var settings = new MemoryDeviceSettings();
        var source = new CloudCalendarSource(rig.Accounts, rig.Api, settings, () => Cph, () => rig.Clock);
        rig.Api.Events["google:me@example.invalid"] = [Ev("google:me@example.invalid", "1", "Design review", "2026-12-14", "10:00", 60)];
        rig.Api.Events["google:team"] = [Ev("google:team", "2", "Team lunch", "2026-12-14", "12:00", 60, "Team")];
        return (source, rig, settings);
    }

    [Fact]
    public async Task NothingIsReadBeforeSigningIn()
    {
        var (source, rig, _) = Make();
        await source.RefreshAsync();
        Assert.Empty(source.Calendars); Assert.Empty(source.EventsIn(Now.AddDays(-5), Now.AddDays(30))); Assert.Empty(rig.Http.Requests);
    }

    [Fact]
    public async Task OnlyTheDefaultCalendarIsOnToStartWithAndTogglesAddAndRemoveEvents()
    {
        var (source, rig, settings) = Make();
        await rig.Connect(CloudProvider.Google);
        await source.RefreshAsync();
        var entries = source.CalendarsOf(CloudProvider.Google);
        Assert.Equal(3, entries.Count);
        Assert.Equal(["me@example.invalid"], entries.Where(e => e.Selected).Select(e => e.Info.RemoteId));
        Assert.Equal(["Design review"], source.EventsIn(Now, Now.AddDays(10)).Select(e => e.Title));
        Assert.Equal("google:me@example.invalid", Assert.Single(source.Calendars).Id);

        source.SetSelected(CloudProvider.Google, "team", true);
        await source.RefreshAsync();
        Assert.Equal(["Design review", "Team lunch"], source.EventsIn(Now, Now.AddDays(10)).Select(e => e.Title));
        source.SetSelected(CloudProvider.Google, "me@example.invalid", false);
        Assert.Equal(["Team lunch"], source.EventsIn(Now, Now.AddDays(10)).Select(e => e.Title));
        // the choice is stored as calendar ids only
        var stored = settings.Get(CloudCalendarSource.SettingsKey)!;
        Assert.Contains("team", stored); Assert.DoesNotContain("Team lunch", stored); Assert.DoesNotContain("refresh", stored);
    }

    [Fact]
    public async Task ChoicesSurviveARestartAndAnotherAccountStartsOverWithItsDefault()
    {
        var (source, rig, settings) = Make();
        await rig.Connect(CloudProvider.Google);
        await source.RefreshAsync();
        source.SetSelected(CloudProvider.Google, "team", true);
        var again = new CloudCalendarSource(rig.Accounts, rig.Api, settings, () => Cph, () => rig.Clock);
        await again.RefreshAsync();
        Assert.Equal(2, again.Calendars.Count);
        // a different account signs in: the old choices do not carry over
        rig.Api.Calendars[CloudProvider.Google][0] = new(CloudProvider.Google, "new@example.invalid", "new@example.invalid", null, true, true, "new@example.invalid");
        await rig.Connect(CloudProvider.Google);
        await again.RefreshAsync();
        Assert.Equal(["new@example.invalid"], again.CalendarsOf(CloudProvider.Google).Where(e => e.Selected).Select(e => e.Info.RemoteId));
    }

    [Fact]
    public async Task EventsMergeWithSubscriptionsInTheHubUnderThePlannersRules()
    {
        var (source, rig, _) = Make();
        await rig.Connect(CloudProvider.Google); await rig.Connect(CloudProvider.Microsoft);
        rig.Api.Events["microsoft:ms-default"] = [Ev("microsoft:ms-default", "m1", "Planning", "2026-12-14", "09:00", 30, "Calendar"), Ev("microsoft:ms-default", "m1", "Planning", "2026-12-14", "09:00", 30, "Calendar")];
        await source.RefreshAsync();
        var ics = new FixedCalendarSource("ics", [new CalendarInfo("sub", "Family", "Subscribed")], [Ev("sub", "f1", "Choir", "2026-12-14", "18:00", 60, "Family")]);
        var hub = new CalendarEventsHub(); hub.Add(ics); hub.Add(source); hub.Configure(true, true);
        var day = hub.PlannerEventsOn(new DateOnly(2026, 12, 14), Cph);
        Assert.Equal(["Planning", "Design review", "Choir"], day.Select(e => e.Title));      // ordered by start, the duplicate Planning event shows once
        hub.Configure(true, false);
        Assert.All(hub.PlannerEventsOn(new DateOnly(2026, 12, 14), Cph), e => Assert.Equal("Busy", e.Title));
        Assert.True(hub.AnyConnected);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheEarlierEventsAndSaysSo()
    {
        var (source, rig, _) = Make();
        await rig.Connect(CloudProvider.Google);
        await source.RefreshAsync();
        rig.Clock = Now.AddHours(3);
        rig.Api.FailEvents = new CloudCalendarException(CloudFailure.Unavailable);
        await source.RefreshAsync();
        var status = source.StatusOf(CloudProvider.Google);
        Assert.Equal(CalendarSourceState.Failed, status.State); Assert.Equal("The calendar service could not be reached.", status.Problem);
        Assert.Contains("Couldn't refresh", status.Text(rig.Clock));
        Assert.Single(source.EventsIn(Now, Now.AddDays(10)));
    }

    [Fact]
    public async Task ARevokedSignInIsShownAsSignInAgainAndNeverThrows()
    {
        var (source, rig, _) = Make();
        await rig.Connect(CloudProvider.Microsoft);
        rig.Clock = Now.AddHours(3);
        rig.Http.Handler = _ => FakeHttp.Json("""{"error":"invalid_grant"}""", 400);
        await source.RefreshAsync();
        Assert.Equal(CalendarSourceState.Failed, source.StatusOf(CloudProvider.Microsoft).State);
        Assert.Equal("Sign in again to refresh this calendar.", source.StatusOf(CloudProvider.Microsoft).Problem);
        Assert.True(rig.Accounts.Account(CloudProvider.Microsoft)!.NeedsReconnect);
    }

    [Fact]
    public async Task SigningOutForgetsTheCalendarsChoicesAndEvents()
    {
        var (source, rig, settings) = Make();
        await rig.Connect(CloudProvider.Google);
        await source.RefreshAsync();
        rig.Accounts.Disconnect(CloudProvider.Google); source.Forget(CloudProvider.Google);
        Assert.Empty(source.Calendars); Assert.Empty(source.EventsIn(Now.AddDays(-5), Now.AddDays(30)));
        Assert.True(settings.Get(CloudCalendarSource.SettingsKey) is null or "{}");
    }

    // ---- The block store ----

    [Fact]
    public async Task ReadOnlyAccessCannotWriteAndWriteAccessIsAskedForOnlyOnRequest()
    {
        var rig = new Rig(); var store = new CloudCalendarBlockStore(rig.Accounts, rig.Api);
        Assert.Equal(BlockAccess.NotConnected, await store.AccessAsync("google"));
        await rig.Connect(CloudProvider.Google);
        Assert.Equal(BlockAccess.ReadOnly, await store.AccessAsync("google"));
        Assert.Empty(await store.WritableCalendarsAsync());
        await Assert.ThrowsAsync<BlockFailure>(() => store.ResolveCalendarAsync("google:team"));
        Assert.Single(rig.Browser.Opened);                                   // only the read sign-in so far
        rig.Granted = string.Join(' ', CloudProvider.Google.WriteScopes());
        Assert.True(await store.RequestWriteAccessAsync("google"));
        Assert.Equal(2, rig.Browser.Opened.Count); Assert.Contains("calendar.events", rig.Browser.Opened[1]);
        Assert.Equal(BlockAccess.Full, await store.AccessAsync("google"));
        Assert.Equal(new[] { "Team", "me@example.invalid" }.Order(), (await store.WritableCalendarsAsync()).Select(c => c.Title).Order());   // the read-only Holidays calendar is not offered
    }

    [Fact]
    public async Task TheCalendarNamedTaskfoldIsFoundOrCreatedOnOutlookAndGoogleMustChoose()
    {
        var rig = new Rig(); var store = new CloudCalendarBlockStore(rig.Accounts, rig.Api);
        await rig.Connect(CloudProvider.Microsoft, write: true); await rig.Connect(CloudProvider.Google, write: true);
        var made = await store.ResolveCalendarAsync("microsoft:");
        Assert.Equal("Taskfold", made.Title); Assert.Contains("calendar Taskfold", rig.Api.Log);
        rig.Api.Log.Clear();
        Assert.Equal(made.Id, (await store.ResolveCalendarAsync("microsoft:")).Id); Assert.Empty(rig.Api.Log);   // found the second time
        var e = await Assert.ThrowsAsync<BlockFailure>(() => store.ResolveCalendarAsync("google:"));
        Assert.Contains("Choose an existing calendar", e.Message);
        var gone = await Assert.ThrowsAsync<BlockFailure>(() => store.ResolveCalendarAsync("google:holidays"));   // read-only
        Assert.True(gone.CalendarUnavailable);
        Assert.True((await Assert.ThrowsAsync<BlockFailure>(() => store.ResolveCalendarAsync("microsoft:nope"))).CalendarUnavailable);
    }

    [Fact]
    public async Task OnlyMarkedEventsInTheChosenCalendarAreEverDeleted()
    {
        var rig = new Rig(); var store = new CloudCalendarBlockStore(rig.Accounts, rig.Api);
        await rig.Connect(CloudProvider.Microsoft, write: true);
        var s = At("2026-12-14", "09:00");
        rig.Api.Marked["microsoft:ms-default"] = [new CloudMarkedEvent("ours", "a", "A", s, s.AddHours(1), Now)];
        var plan = new BlockPlan(); plan.Deletes.AddRange(["ours", "someone-elses-meeting"]);
        await store.ApplyAsync(plan, "microsoft:ms-default");
        Assert.Equal(["delete ours"], rig.Api.Log);                        // the event that does not carry the marker was left alone
    }

    [Fact]
    public async Task ApplyCreatesUpdatesAndDeletesAndRemoveAllClearsEverythingMarked()
    {
        var rig = new Rig(); var store = new CloudCalendarBlockStore(rig.Accounts, rig.Api);
        await rig.Connect(CloudProvider.Google, write: true);
        var a = new TaskBlock("a", "A", At("2026-12-14", "09:00"), At("2026-12-14", "10:00"));
        var plan = new BlockPlan(); plan.Creates.Add(a);
        var created = await store.ApplyAsync(plan, "google:team");
        var id = created["a"];
        var update = new BlockPlan(); update.Updates.Add(new BlockUpdate(id, a with { Title = "A2" }));
        await store.ApplyAsync(update, "google:team");
        Assert.Equal("A2", Assert.Single(await store.MarkedEventsAsync("google:team", Now, Now.AddDays(14))).Title);
        Assert.Equal(1, await store.RemoveAllAsync("google:team"));
        Assert.Empty(await store.MarkedEventsAsync("google:team", Now, Now.AddDays(14)));
    }

    [Fact]
    public async Task AnEndToEndPassMovesATaskWhenTheEventIsMovedInTheCalendar()
    {
        var rig = new Rig(); var store = new CloudCalendarBlockStore(rig.Accounts, rig.Api);
        await rig.Connect(CloudProvider.Microsoft, write: true);
        var settings = new MemoryDeviceSettings();
        var c = new CalendarBlocksController(store, settings, () => Cph, () => Now);
        var task = Tk("a", "Write report", "2026-12-14", "09:00", 60);
        var tasks = new List<System.Text.Json.Nodes.JsonObject> { task };
        IReadOnlyList<LinkAction>? applied = null;
        c.ConfigureLink(() => tasks, actions => { applied = actions; tasks = CalendarLink.Applying(actions, tasks); return System.Threading.Tasks.Task.FromResult(true); });
        c.Bind("acct");
        await c.EnableAsync("microsoft");
        await c.SyncAsync(tasks);
        var calendar = (await store.WritableCalendarsAsync()).First(x => x.Title == "Taskfold").Id;
        var events = rig.Api.Marked[calendar];
        events[0] = events[0] with { Start = At("2026-12-14", "13:00"), End = At("2026-12-14", "14:00") };      // dragged in Outlook
        await c.SyncAsync(tasks);
        Assert.Equal("13:00", (string?)tasks[0]["due_time"]); Assert.Equal("Moved to 13:00 from Calendar", Assert.Single(applied!).Message);
        rig.Api.Log.Clear();
        await c.SyncAsync(tasks);
        Assert.Empty(rig.Api.Log);                                         // settled: nothing written back over the person's edit
    }
}
