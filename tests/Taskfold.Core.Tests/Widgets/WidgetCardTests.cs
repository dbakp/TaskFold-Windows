using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Widgets;

public class WidgetCardTests
{
    const string User = "11111111-1111-1111-1111-111111111111";
    static readonly DateOnly Today = new(2026, 12, 12);
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    static JsonObject Task(string id, string title, string? due = null, int priority = 4, string? project = null, int? minutes = null, string? deadline = null,
        bool done = false, string? parent = null, string? completedAt = null) => new()
    {
        ["id"] = id, ["user_id"] = User, ["title"] = title, ["due_date"] = due, ["priority"] = priority, ["project_id"] = project, ["duration_minutes"] = minutes,
        ["deadline_date"] = deadline, ["completed"] = done, ["parent_id"] = parent, ["completed_at"] = completedAt, ["description"] = "",
    };

    static WidgetInputs Inputs(IEnumerable<JsonObject>? tasks = null, IEnumerable<JsonObject>? viewOrders = null, FocusSession? focus = null, WidgetCapacityInput? capacity = null, bool hide = false)
        => new()
        {
            Source = new ListSource
            {
                UserId = User, Tasks = (tasks ?? Sample()).ToList(), ViewOrders = (viewOrders ?? []).ToList(),
                Projects = [new() { ["id"] = "p-site", ["name"] = "Website relaunch", ["color"] = "blue" }, new() { ["id"] = "p-home", ["name"] = "Home", ["color"] = "green" }],
                Labels = [new() { ["id"] = "l-errand", ["name"] = "errand" }],
            },
            Today = Today, Zone = TimeZoneInfo.Utc, Now = Now, Focus = focus, CapacityToday = capacity, HideTitles = hide,
        };

    static List<JsonObject> Sample() =>
    [
        Task("t-over", "Send the invoice", "2026-12-10", 1, "p-site", 30, "2026-12-11"),
        Task("t-today", "Water the plants", "2026-12-12", 3, "p-home", 10),
        Task("t-today2", "Review homepage copy", "2026-12-12", 2, "p-site", 60, "2026-12-15"),
        Task("t-sub", "Check alt text", "2026-12-12", 4, "p-site", 5, null, false, "t-today2"),
        Task("t-tom", "Plan week menu", "2026-12-13", 4, "p-home", 20),
        Task("t-inbox", "Call the dentist", null, 1),
        Task("t-inbox2", "Read the typography book", null, 4),
        Task("t-done", "Book flights", "2026-12-12", 4, "p-home", null, null, true, null, "2026-12-11T09:00:00Z"),
    ];

    [Fact]
    public void EveryWidgetKindHasADefinitionWithTheMacsKindId()
    {
        Assert.Equal(12, WidgetCatalog.All.Count);
        Assert.Equal(12, WidgetCatalog.All.Select(d => d.Id).Distinct().Count());
        Assert.Equal(Enum.GetValues<WidgetKind>().Length, WidgetCatalog.All.Count);
        Assert.Equal(["TaskfoldToday", "TaskfoldFocus", "TaskfoldWeek", "TaskfoldCapture", "TaskfoldDeadlines", "TaskfoldSmallWindow", "TaskfoldMyList", "TaskfoldDayCapacity", "TaskfoldInboxReset", "TaskfoldPinnedNote", "TaskfoldFocusSession", "TaskfoldProjectPulse"],
            WidgetCatalog.All.Select(d => d.Id));
        Assert.All(WidgetCatalog.All, d => Assert.NotEmpty(d.Sizes));
    }

    [Fact]
    public void TodayListsOverdueFirstAndCountsOpenTasks()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Today, Inputs());
        Assert.Equal("Today", card.Title);
        Assert.Equal("Sat, Dec 12", card.Subtitle);
        Assert.Equal("4", card.Headline); // overdue invoice, plants, review copy, alt text; the completed task and tomorrow's are left out
        Assert.Equal("Send the invoice", card.Items[0].Title);
        Assert.StartsWith("Overdue · P1", card.Items[0].Detail);
        Assert.Contains(card.Items, i => i.Title == "Check alt text" && i.Detail.StartsWith("Review homepage copy"));
        Assert.DoesNotContain(card.Items, i => i.Title == "Book flights");
        Assert.Equal("taskfold://task/t-over", card.Items[0].Url);
        Assert.Equal(WidgetState.Ready, card.State);
    }

    [Fact]
    public void TodayWithNothingSaysAllClear()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Today, Inputs([Task("t1", "Later", "2026-12-20")]));
        Assert.Equal(WidgetState.Empty, card.State);
        Assert.Equal("All clear for today", card.Message);
        Assert.Equal("0", card.Headline);
        Assert.Empty(card.Items);
    }

    [Fact]
    public void TodayKeepsSevenRowsAndTheTotal()
    {
        var many = Enumerable.Range(0, 12).Select(n => Task("t" + n, "Task " + n, "2026-12-12"));
        var card = WidgetCardBuilder.Card(WidgetKind.Today, Inputs(many));
        Assert.Equal(7, card.Items.Count);
        Assert.Equal(12, card.Total);
        var data = WidgetTemplates.Data(card, WidgetSize.Small);
        Assert.Equal(2, data["items"]!.AsArray().Count);
        Assert.Equal(10, data["more"]!.GetValue<int>());
        Assert.Equal(7, WidgetTemplates.Data(card, WidgetSize.Large)["items"]!.AsArray().Count);
    }

    [Fact]
    public void FocusPicksTheFirstScheduledTaskThenAnUnscheduledPriority()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Focus, Inputs());
        Assert.Equal("Send the invoice", card.Message);
        Assert.Equal("Overdue · P1", card.Hint);
        Assert.Equal("Website relaunch", card.Footer);

        var onlyUndated = WidgetCardBuilder.Card(WidgetKind.Focus, Inputs([Task("a", "Call the dentist", null, 1), Task("b", "Someday thing", null, 4)]));
        Assert.Equal("Call the dentist", onlyUndated.Message);
        Assert.Equal("Unscheduled priority · P1", onlyUndated.Hint);

        var nothing = WidgetCardBuilder.Card(WidgetKind.Focus, Inputs([Task("b", "Someday thing", null, 4)]));
        Assert.Equal("Space to focus", nothing.Message);
        Assert.Equal(WidgetState.Empty, nothing.State);
    }

    [Fact]
    public void WeekCountsTheNextSevenDays()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Week, Inputs());
        Assert.Equal(7, card.Bars.Count);
        Assert.Equal("S", card.Bars[0].Label); // Saturday 12 December 2026
        Assert.Equal(3, card.Bars[0].Count);   // plants, review copy, alt text
        Assert.Equal(100, card.Bars[0].Percent);
        Assert.Equal(1, card.Bars[1].Count);   // plan week menu
        Assert.Equal("4", card.Headline);
        Assert.Equal("1 overdue", card.Footer);
        Assert.Equal("█", WidgetTemplates.Glyph(100));
    }

    [Fact]
    public void CaptureOpensQuickAdd()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Capture, Inputs());
        Assert.Equal("Catch a thought", card.Message);
        Assert.Equal("taskfold://add", card.Url);
        Assert.Contains(card.Actions, a => a.Url == "taskfold://add");
    }

    [Fact]
    public void DeadlineRadarListsMissedAndApproachingCutoffsOnly()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.Deadline, Inputs());
        Assert.Equal(["Send the invoice", "Review homepage copy"], card.Items.Select(i => i.Title));
        Assert.Equal("Missed · Dec 11", card.Items[0].Trailing);
        Assert.Equal("Attention", card.Items[0].Tone);
        Assert.Equal("Dec 15", card.Items[1].Trailing);
        Assert.Equal("1 missed · next 7 days", card.Subtitle);

        var calm = WidgetCardBuilder.Card(WidgetKind.Deadline, Inputs([Task("x", "Far off", null, 4, null, null, "2027-02-01")]));
        Assert.Equal("Room to breathe", calm.Message);
        Assert.Equal("Hard cutoffs · next 7 days", calm.Subtitle);
    }

    [Fact]
    public void SmallWindowFitsKnownEstimatesAndCountsTheUnestimated()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.SmallWindow, Inputs());
        // Ready: undated or due today/earlier. Estimates up to 25 minutes: plants 10, alt text 5. The invoice (30) and the review (60) do not fit.
        Assert.Equal(["Water the plants", "Check alt text"], card.Items.Select(i => i.Title)); // by priority: P3 before P4
        Assert.Equal("10m", card.Items[0].Trailing);
        Assert.Contains("unestimated", card.Footer);

        var none = WidgetCardBuilder.Card(WidgetKind.SmallWindow, Inputs([Task("a", "No estimate", "2026-12-12")]));
        Assert.Equal("Nothing fits yet", none.Message);
        Assert.Equal("1 task needs an estimate. Add one in Taskfold.", none.Hint);
    }

    [Fact]
    public void MyListOffersProjectsLabelsAndFiltersAndRendersTheChosenOne()
    {
        var inputs = Inputs();
        var choices = WidgetCardBuilder.Choices(WidgetKind.MyList, inputs);
        Assert.Equal(["project:p-home", "project:p-site", "label:l-errand"], choices.Select(c => c.Id));
        var card = WidgetCardBuilder.Card(WidgetKind.MyList, inputs, "project:p-site");
        Assert.Equal("Website relaunch", card.Title);
        Assert.Equal("Project", card.Subtitle);
        Assert.Contains(card.Items, i => i.Title == "Send the invoice");
        Assert.DoesNotContain(card.Items, i => i.Title == "Water the plants");
        Assert.Equal("taskfold://project/p-site", card.Url);

        var empty = WidgetCardBuilder.Card(WidgetKind.MyList, inputs, "label:l-errand");
        Assert.Equal("All clear", empty.Message);
    }

    [Fact]
    public void MyListWithoutAChoiceOffersTheChoices()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.MyList, Inputs());
        Assert.Equal(WidgetState.Choose, card.State);
        Assert.Equal("Choose your list", card.Message);
        Assert.Equal(3, card.Choices.Count);
        var gone = WidgetCardBuilder.Card(WidgetKind.MyList, Inputs(), "project:vanished");
        Assert.Equal("Unavailable", gone.Message);
    }

    [Fact]
    public void DayCapacityPrintsWhatIsLeftOrOver()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.DayCapacity, Inputs(capacity: new WidgetCapacityInput(480, 90, 150, 2, 1, true)));
        Assert.Equal("4h", card.Headline); // 480 - 90 - 150 = 240
        Assert.Equal("whole day after known work", card.HeadlineCaption);
        Assert.Equal(["Working", "Calendar", "Tasks"], card.Metrics.Select(m => m.Label));
        Assert.Equal(["8h", "1h 30m", "2h 30m"], card.Metrics.Select(m => m.Value));
        Assert.Equal("2 unestimated · 1 overdue outside plan", card.Hint);

        var over = WidgetCardBuilder.Card(WidgetKind.DayCapacity, Inputs(capacity: new WidgetCapacityInput(240, 0, 300, 0, 0, false)));
        Assert.Equal("1h over", over.Headline);
        Assert.Equal("over the day’s budget", over.HeadlineCaption);
        Assert.Equal("—", over.Metrics[1].Value);
        Assert.Equal("Calendar not included", over.Footer);

        Assert.Equal(WidgetState.OpenApp, WidgetCardBuilder.Card(WidgetKind.DayCapacity, Inputs()).State);
    }

    [Fact]
    public void InboxResetCountsPrioritiesAndUndated()
    {
        var card = WidgetCardBuilder.Card(WidgetKind.InboxReset, Inputs());
        Assert.Equal("2", card.Headline);
        Assert.Equal("open in Inbox", card.HeadlineCaption);
        Assert.Equal("1 priorities · 2 without dates", card.Hint);
        Assert.Equal("Review all 2", card.Footer);
        var clear = WidgetCardBuilder.Card(WidgetKind.InboxReset, Inputs([Task("x", "Filed", "2026-12-20", 4, "p-home")]));
        Assert.Equal("Clear", clear.Headline);
        Assert.Equal("Room for a fresh thought", clear.HeadlineCaption);
        var seven = WidgetCardBuilder.Card(WidgetKind.InboxReset, Inputs(Enumerable.Range(0, 8).Select(n => Task("i" + n, "Item " + n))));
        Assert.Equal("Review 5 of 8", seven.Footer);
    }

    [Fact]
    public void PinnedNoteShowsOnlyPinnedNotes()
    {
        var tasks = Sample();
        tasks[1]["description"] = "Fern needs water on Saturdays.\n\nMist the orchid.";
        var pin = new JsonObject { ["id"] = PinnedNotes.Key("t-today"), ["user_id"] = User, ["ids"] = new JsonArray("t-today") };
        var inputs = Inputs(tasks, [pin]);
        var choices = WidgetCardBuilder.Choices(WidgetKind.PinnedNote, inputs);
        Assert.Single(choices);
        Assert.Equal("t-today", choices[0].Id);
        var card = WidgetCardBuilder.Card(WidgetKind.PinnedNote, inputs, "t-today");
        Assert.Contains("Fern needs water", card.Message);
        Assert.Equal("Water the plants", card.Hint);
        Assert.Equal("taskfold://task/t-today", card.Url);
        Assert.Equal(WidgetState.Choose, WidgetCardBuilder.Card(WidgetKind.PinnedNote, inputs, "t-over").State); // not pinned
        Assert.Equal("Keep a thought close", WidgetCardBuilder.Card(WidgetKind.PinnedNote, Inputs()).Message);
    }

    [Fact]
    public void FocusSessionShowsWhenItEndsAndExpires()
    {
        var idle = WidgetCardBuilder.Card(WidgetKind.FocusSession, Inputs());
        Assert.Equal("No focus session", idle.Message);

        var taskId = "22222222-2222-2222-2222-222222222222";
        var tasks = Sample(); tasks.Add(Task(taskId, "Write the report", "2026-12-12"));
        var session = FocusSession.Start(taskId, 25, Now);
        var card = WidgetCardBuilder.Card(WidgetKind.FocusSession, Inputs(tasks, focus: session));
        Assert.Equal("Write the report", card.Message);
        Assert.Equal(TimeFormat.Short(new TimeOnly(10, 25)), card.Headline); // the machine's clock style, so any culture
        Assert.Equal("ends at", card.HeadlineCaption);
        Assert.Equal("25m left", card.Hint);
        Assert.Equal(Now.AddMinutes(25), card.ExpiresAt);
        Assert.Equal(card, card.At(Now.AddMinutes(24)));
        Assert.Equal("Session finished", card.At(Now.AddMinutes(26)).Message);

        var paused = WidgetCardBuilder.Card(WidgetKind.FocusSession, Inputs(tasks, focus: session.Paused(Now.AddMinutes(10))));
        Assert.Equal("Paused", paused.Subtitle);
        Assert.Equal("15m", paused.Headline);
        Assert.Null(paused.ExpiresAt);
    }

    [Fact]
    public void ProjectPulseSummarisesProgress()
    {
        var tasks = Sample();
        tasks.Add(Task("t-won", "Ship the header", "2026-12-09", 4, "p-site", null, null, true, null, "2026-12-11T09:00:00Z"));
        var inputs = Inputs(tasks);
        Assert.Equal(["p-home", "p-site"], WidgetCardBuilder.Choices(WidgetKind.ProjectPulse, inputs).Select(c => c.Id));
        var card = WidgetCardBuilder.Card(WidgetKind.ProjectPulse, inputs, "p-site");
        // Top-level site tasks: invoice, review copy, ship header (done); the subtask is not counted.
        Assert.Equal("33%", card.Headline);
        Assert.Equal(["Open", "Done", "Overdue"], card.Metrics.Select(m => m.Label));
        Assert.Equal(["2", "1", "1"], card.Metrics.Select(m => m.Value));
        Assert.Equal(7, card.Bars.Count);
        Assert.Equal(1, card.Bars[5].Count); // yesterday, 11 December
        Assert.Equal("1 finished in the last 7 days", card.Footer);
        Assert.Equal("Send the invoice", card.Items[0].Title);
    }

    [Fact]
    public void HideTitlesRemovesNamesFromEveryCard()
    {
        var inputs = Inputs(hide: true);
        var snapshot = WidgetCardBuilder.Snapshot(inputs);
        var json = snapshot.ToJson();
        foreach (var name in new[] { "Send the invoice", "Water the plants", "Call the dentist", "Review homepage copy" })
            Assert.DoesNotContain(name, json);
        Assert.Equal("Private task", WidgetCardBuilder.Card(WidgetKind.Focus, inputs).Message);
    }

    [Fact]
    public void SnapshotHoldsAllTwelveWidgetsAndRoundTrips()
    {
        var snapshot = WidgetCardBuilder.Snapshot(Inputs(capacity: new WidgetCapacityInput(480, 0, 60, 0, 0, false)));
        Assert.Equal(9, snapshot.Cards.Count);
        Assert.Equal(3, snapshot.Choosable.Count);
        Assert.Equal(snapshot.Choosable["TaskfoldMyList"].Choices.Count, snapshot.Choosable["TaskfoldMyList"].Cards.Count);
        var again = WidgetSnapshot.FromJson(snapshot.ToJson());
        Assert.Equal(snapshot.Cards["TaskfoldToday"].Items.Count, again.Cards["TaskfoldToday"].Items.Count);
        Assert.Equal(snapshot.Cards["TaskfoldToday"].Items[0], again.Cards["TaskfoldToday"].Items[0]);
        Assert.Equal(snapshot.UpdatedAt, again.UpdatedAt);
        Assert.Equal(snapshot.Choosable["TaskfoldProjectPulse"].Cards["p-site"].Headline, again.Choosable["TaskfoldProjectPulse"].Cards["p-site"].Headline);
    }

    [Fact]
    public void UnreadableOrMissingSnapshotAsksToOpenTheApp()
    {
        foreach (var json in new[] { null, "", "not json", "{\"version\":99}" })
        {
            var s = WidgetSnapshot.FromJson(json);
            foreach (var d in WidgetCatalog.All)
            {
                var card = s.CardFor(d.Id, null, Now);
                Assert.Equal(WidgetState.OpenApp, card.State);
                Assert.Equal("Open Taskfold", card.Message);
            }
        }
    }

    [Fact]
    public void CardsOlderThanADayAskToRefresh()
    {
        var snapshot = WidgetCardBuilder.Snapshot(Inputs());
        Assert.Equal("", snapshot.CardFor("TaskfoldToday", null, Now.AddHours(2)).Footer);
        Assert.Equal("Open Taskfold to refresh", snapshot.CardFor("TaskfoldToday", null, Now.AddHours(25)).Footer);
        Assert.Equal(WidgetState.Choose, snapshot.CardFor("TaskfoldMyList", null, Now).State);
        Assert.Equal("Website relaunch", snapshot.CardFor("TaskfoldMyList", "project:p-site", Now).Title);
    }

    [Fact]
    public void TheAdaptiveTemplateIsValidAndTheDataBindsEveryField()
    {
        var template = JsonNode.Parse(WidgetTemplates.Template)!.AsObject();
        Assert.Equal("AdaptiveCard", template["type"]!.GetValue<string>());
        Assert.Equal("1.5", template["version"]!.GetValue<string>());
        var bindings = System.Text.RegularExpressions.Regex.Matches(WidgetTemplates.Template, @"\$\{([A-Za-z]+)\}").Select(m => m.Groups[1].Value).ToHashSet();
        // Names bound inside a $data repeat come from the repeated row; the rest must exist at the top of the data.
        var inRows = new HashSet<string> { "detail", "trailing", "tone", "hasDetail", "hasTrailing", "count", "glyph", "label", "value", "id" };
        foreach (var size in Enum.GetValues<WidgetSize>())
            foreach (var d in WidgetCatalog.All)
            {
                var snapshot = WidgetCardBuilder.Snapshot(Inputs(capacity: new WidgetCapacityInput(480, 0, 60, 0, 0, false)));
                var card = d.NeedsChoice ? snapshot.Choosable[d.Id].Cards.Values.FirstOrDefault() ?? WidgetCardBuilder.ChooseCard(d.Kind, [], false) : snapshot.Cards[d.Id];
                var data = WidgetTemplates.Data(card, size);
                foreach (var name in bindings.Where(b => !inRows.Contains(b) && b != "title" && b != "url")) Assert.True(data.ContainsKey(name), $"{d.Id} {size}: no data for {name}");
                Assert.NotNull(data["title"]); Assert.NotNull(data["url"]);
                Assert.StartsWith("taskfold://", data["url"]!.GetValue<string>());
            }
    }

    [Fact]
    public void EveryLinkIsATaskfoldLinkTheAppRoutes()
    {
        var snapshot = WidgetCardBuilder.Snapshot(Inputs(capacity: new WidgetCapacityInput(480, 0, 60, 0, 0, false)));
        var cards = snapshot.Cards.Values.Concat(snapshot.Choosable.Values.SelectMany(s => s.Cards.Values));
        foreach (var card in cards)
        {
            var urls = new[] { card.Url }.Concat(card.Items.Select(i => i.Url)).Concat(card.Actions.Select(a => a.Url));
            foreach (var url in urls) Assert.True(TaskfoldLink.Parse(url) is { } link && link.Kind != TaskfoldLinkKind.Unknown, "not routable: " + url);
        }
    }
}
