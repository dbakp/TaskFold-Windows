using System.Text.Json.Nodes;
using Xunit;

namespace Taskfold.Core.Tests;

public class BrainDumpTests
{
    private const string Account = "owner", TodayKey = "2026-11-11";
    private static readonly BrainDumpWorkspace Workspace = new("owner", Guid.NewGuid());
    private static readonly Guid Session = Guid.NewGuid();

    // Stand-in for Quick Add: "tomorrow", "p1", "#Work", "this evening", "someday" (tests only).
    private static BrainDumpEntry Quick(string text, JsonObject draft)
    {
        var t = draft.Clone(); var tokens = new List<BrainDumpToken>(); var words = text.Split(' ').ToList(); BrainDumpSlot? slot = null;
        if (words.Remove("tomorrow")) { t["due_date"] = "2026-11-12"; tokens.Add(new("due_date", "Tomorrow")); }
        if (words.Remove("p1")) { t["priority"] = 1; tokens.Add(new("priority", "P1")); }
        if (words.Remove("#Work")) { t["project_id"] = "work"; tokens.Add(new("project_id", "Work")); }
        var joined = string.Join(" ", words);
        if (joined.EndsWith(" this evening")) { slot = BrainDumpSlot.Evening; joined = joined[..^13]; tokens.Add(new("planning", "This Evening")); }
        else if (joined.EndsWith(" someday")) { slot = BrainDumpSlot.Someday; joined = joined[..^8]; tokens.Add(new("planning", "Someday")); }
        t["title"] = joined;
        return new BrainDumpEntry(t, tokens, Array.Empty<string>(), slot);
    }
    private static string Planned(JsonObject t) => t.StrOr("due_date");
    private static BrainDumpParsed Parse(string text) => BrainDump.Parse(text, Account, Quick, Planned, TodayKey);

    [Fact]
    public void InputBounds()
    {
        Assert.Equal("call Anna", BrainDump.Input("  call Anna \n"));
        foreach (var bad in new[] { "", "  \n ", "a\0b", new string('x', 8_001) }) Assert.Throws<BrainDumpFailure>(() => BrainDump.Input(bad));
        Assert.Equal(8_000, BrainDump.Input(new string('x', 8_000)).Length);
        Assert.Equal(8_000, BrainDump.Input(new string('é', 8_000)).Length);
    }

    [Fact]
    public void SplitsOnNewlinesBulletsNumbersAndCheckboxes()
    {
        var text = "- Buy milk\n* Call Anna\n• Book dentist\n1. Pay rent\n2) Send invoice\n[ ] Water plants\n[x] Take out bins\n\n   \nPlain line";
        Assert.Equal(new[] { "Buy milk", "Call Anna", "Book dentist", "Pay rent", "Send invoice", "Water plants", "Take out bins", "Plain line" }, BrainDump.Split(text).Phrases.ToArray());
    }

    [Fact]
    public void SplitsOnSemicolonsAndAndThen()
    {
        Assert.Equal(new[] { "Email Sam", "book flights", "pack the bag", "sleep" }, BrainDump.Split("Email Sam; book flights and then pack the bag AND THEN sleep").Phrases.ToArray());
        Assert.Equal(new[] { "Call Anna" }, BrainDump.Split("Call Anna;").Phrases.ToArray());
        Assert.Equal(new[] { "salt;pepper" }, BrainDump.Split("salt;pepper").Phrases.ToArray());
        Assert.Equal(new[] { "Rock and roll", "some" }, BrainDump.Split("Rock and roll and then some").Phrases.ToArray());
    }

    [Fact]
    public void ParagraphWithoutSeparatorsStaysOneTaskAndSplitterIsDeterministic()
    {
        Assert.Equal(new[] { "Buy milk and eggs for the party on Friday" }, BrainDump.Split("Buy milk and eggs for the party on Friday").Phrases.ToArray());
        Assert.Equal(new[] { "Windows", "lines", "and more", "here" }, BrainDump.Split("Windows\r\nlines\rand more\u2028here").Phrases.ToArray());
        var text = "b\na\nc; d\ne";
        Assert.Equal(BrainDump.Split(text), BrainDump.Split(text));
        Assert.Equal(new[] { "b", "a", "c", "d", "e" }, BrainDump.Split(text).Phrases.ToArray());
    }

    [Fact]
    public void SanitizeTrimsDedupesAndDropsEmptyAndControlCharacters()
    {
        var result = BrainDump.Sanitize(new[] { "  Call Anna  ", "call anna", "CALL ANNA ", "", "   ", "Tab\there", "Line\nbreak", "nul\0byte", "Café", "café" });
        Assert.Equal(new[] { "Call Anna", "Tab here", "Line break", "nulbyte", "Café" }, result.Phrases.ToArray());
        Assert.Equal(0, result.Omitted);
    }

    [Fact]
    public void SanitizeLimitsLengthAndCount()
    {
        Assert.Equal(200, BrainDump.Sanitize(new[] { new string('a', 300) }).Phrases[0].Length);
        var family = BrainDump.Sanitize(new[] { string.Concat(Enumerable.Repeat("\U0001F469‍\U0001F467‍\U0001F466", 250)) }).Phrases[0];
        Assert.Equal(200, new System.Globalization.StringInfo(family).LengthInTextElements);
        var many = BrainDump.Sanitize(Enumerable.Range(1, 40).Select(i => "Task " + i));
        Assert.Equal(25, many.Phrases.Count); Assert.Equal(15, many.Omitted); Assert.Equal("Task 1", many.Phrases[0]); Assert.Equal("Task 25", many.Phrases[^1]);
    }

    [Fact]
    public void ParseAddsChipsInOrderAndTheEveningRule()
    {
        var parsed = Parse("Call Anna tomorrow p1 #Work");
        Assert.Equal("Call Anna", parsed.Task.StrOr("title")); Assert.Equal(1, parsed.Task.Int("priority"));
        Assert.Equal(new[] { "due_date", "priority", "project_id" }, parsed.Chips.Select(c => c.Group).ToArray()); Assert.True(parsed.IsValid);
        var evening = Parse("Read a book this evening");
        Assert.Equal(BrainDumpSlot.Evening, evening.Planning); Assert.Equal("2026-11-11", evening.Task.StrOr("due_date"));
        var later = Parse("Read a book tomorrow this evening");
        Assert.Null(later.Planning); Assert.Equal("2026-11-12", later.Task.StrOr("due_date")); Assert.NotEmpty(later.Warnings);
        Assert.Equal(BrainDumpSlot.Someday, Parse("Learn piano someday").Planning);
        Assert.Null(Parse("Plain task").Planning);
        Assert.False(Parse("tomorrow").IsValid);
    }

    // Stand-in for Planning.filingNewTask: one list row per slot, ids appended.
    private static IEnumerable<Mutation> File(JsonObject task, BrainDumpSlot slot, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows)
    {
        var key = slot == BrainDumpSlot.Evening ? "planning:evening:" + TodayKey : "planning:someday";
        var existing = rows.FirstOrDefault(r => r.Id() == key);
        var ids = existing?.Strings("ids") ?? new List<string>(); ids.Add(task.Id());
        yield return new Mutation { Table = "view_orders", RecordId = key, Method = existing is null ? Mutation.Post : Mutation.Patch, Fields = new JsonObject { ["id"] = key, ["ids"] = Rec.ArrayOf(ids) } };
    }

    [Fact]
    public void FilingBuildsOneListPerSlotAcrossSeveralTasks()
    {
        var a = Parse("One this evening"); var b = Parse("Two this evening"); var c = Parse("Three someday"); var d = Parse("Four someday");
        var changes = BrainDump.Filing(new[] { (a.Task, BrainDumpSlot.Evening), (b.Task, BrainDumpSlot.Evening), (c.Task, BrainDumpSlot.Someday), (d.Task, BrainDumpSlot.Someday) },
            new List<JsonObject>(), new List<JsonObject>(), File);
        Assert.Equal(2, changes.Count);
        var evening = changes.First(m => m.RecordId == "planning:evening:" + TodayKey);
        Assert.Equal(new[] { a.Task.Id(), b.Task.Id() }, evening.Fields.Strings("ids").ToArray()); Assert.Equal(Mutation.Post, evening.Method);
        Assert.Equal(new HashSet<string> { c.Task.Id(), d.Task.Id() }, changes.First(m => m.RecordId == "planning:someday").Fields.Strings("ids").ToHashSet());
    }

    [Fact]
    public void AccessibilityLabelAndSummary()
    {
        var parsed = Parse("Call Anna tomorrow #Work");
        var label = BrainDump.AccessibilityLabel(3, 7, parsed.Task.StrOr("title"), parsed.Chips);
        Assert.StartsWith("Proposed task 3 of 7, Call Anna, ", label); Assert.EndsWith("Work project", label);
        Assert.Equal("Add 1 task", BrainDump.Summary(1)); Assert.Equal("Add 7 tasks", BrainDump.Summary(7));
    }

    [Fact]
    public void ReviewMoveEditToggleAndLines()
    {
        var rows = new List<BrainDumpReviewRow> { new("One"), new("Two"), new("Three") };
        var ids = rows.Select(r => r.Id).ToList();
        Assert.Equal(1, BrainDumpReview.Move(ids[2], -1, rows));
        Assert.Equal(new[] { "One", "Three", "Two" }, rows.Select(r => r.Text).ToArray());
        Assert.Null(BrainDumpReview.Move(ids[0], -1, rows)); Assert.Null(BrainDumpReview.Move(ids[1], 2, rows)); Assert.Null(BrainDumpReview.Move(Guid.NewGuid(), 1, rows));
        rows[0].Text = "One tomorrow"; rows[2].Included = false;
        var lines = BrainDumpReview.Items(rows, Parse);
        Assert.Equal(new[] { "One", "Three" }, lines.Select(l => l.Task.StrOr("title")).ToArray());
        Assert.Equal(new[] { 1, 2 }, lines.Select(l => l.Number).ToArray()); Assert.Equal("2026-11-12", lines[0].Task.StrOr("due_date"));
        rows[1].Text = "tomorrow";
        Assert.Single(BrainDumpReview.Items(rows, Parse));
    }

    [Fact]
    public void SessionAcceptsOnlyTheLiveGeneration()
    {
        var run = new BrainDumpSession(new BrainDumpRequest(Workspace, Session));
        var first = run.Begin(Workspace, Session)!.Value; var second = run.Begin(Workspace, Session)!.Value;
        Assert.Null(run.Receive(new[] { "Old" }, first, Workspace, Session));
        Assert.Equal(new[] { "New" }, run.Receive(new[] { " New ", "new" }, second, Workspace, Session)!.Phrases.ToArray());
        Assert.Null(run.Receive(new[] { "Again" }, second, Workspace, Session));
    }

    [Fact]
    public void CancelCloseAndWorkspaceChangeDiscardResults()
    {
        var request = new BrainDumpRequest(Workspace, Session);
        var run = new BrainDumpSession(request);
        var stopped = run.Begin(Workspace, Session)!.Value; run.Stop();
        Assert.Null(run.Receive(new[] { "A" }, stopped, Workspace, Session));
        var token = run.Begin(Workspace, Session)!.Value;
        Assert.Null(run.Receive(new[] { "A" }, token, Workspace with { Account = "other" }, Session));
        Assert.Null(run.Receive(new[] { "A" }, token, Workspace, Guid.NewGuid()));
        run.Close();
        Assert.Null(run.Begin(Workspace, Session)); Assert.Null(run.Receive(new[] { "A" }, token, Workspace, Session));
        Assert.Null(new BrainDumpSession(request).Begin(Workspace with { Generation = Guid.NewGuid() }, Session));
    }

    [Fact]
    public void EmptyResultFailsWithoutConsumingTheTokenAndRequestNeedsAnAccount()
    {
        var run = new BrainDumpSession(new BrainDumpRequest(Workspace, Session));
        var token = run.Begin(Workspace, Session)!.Value;
        Assert.Throws<BrainDumpFailure>(() => run.Receive(new[] { "", "  " }, token, Workspace, Session));
        Assert.NotNull(run.Receive(new[] { "A" }, token, Workspace, Session));
        Assert.Throws<BrainDumpFailure>(() => new BrainDumpRequest(new BrainDumpWorkspace("", Guid.NewGuid()), Session));
    }
}
