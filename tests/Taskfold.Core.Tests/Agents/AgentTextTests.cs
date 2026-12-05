using System.Globalization;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

// Port of the Mac's AgentTextTests: the snippets the Connect sheet offers and the sentences the activity log shows (Windows paths).
public class AgentTextTests
{
    const string Path = @"C:\Users\you\AppData\Local\Programs\Taskfold\Taskfold.exe";
    static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-GB");
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);

    [Fact]
    public void ClaudeCodeSnippet_IsTheDocumentedCommand() =>
        Assert.Equal("claude mcp add taskfold -- \"" + Path + "\" --mcp --connection 7Q4-K2M", AgentSnippet.Text(AgentKind.ClaudeCode, "7Q4-K2M", Path));

    [Fact]
    public void OtherApp_GetsThePlainCommand() =>
        Assert.Equal("\"" + Path + "\" --mcp --connection 7Q4-K2M", AgentSnippet.Text(AgentKind.Other, "7Q4-K2M", Path));

    [Fact]
    public void ClaudeDesktopSnippet_IsAValidJsonEntry_WithEscapedBackslashes()
    {
        var text = AgentSnippet.Text(AgentKind.ClaudeDesktop, "7Q4-K2M", Path);
        var o = (JsonObject)JsonNode.Parse("{" + text + "}")!;
        var entry = (JsonObject)o["taskfold"]!;
        Assert.Equal(Path, (string?)entry["command"]);
        Assert.Equal(["--mcp", "--connection", "7Q4-K2M"], ((JsonArray)entry["args"]!).Select(n => (string?)n));
        Assert.Contains(@"C:\\Users\\you", text); // a backslash is doubled in JSON, so the pasted line is valid
    }

    [Fact]
    public void ASpacedPath_StaysOneArgument()
    {
        var spaced = @"C:\Program Files\Taskfold App\Taskfold.exe";
        Assert.Equal("\"" + spaced + "\" --mcp --connection AAA-BBB", AgentSnippet.Text(AgentKind.Other, "AAA-BBB", spaced));
        var o = (JsonObject)JsonNode.Parse("{" + AgentSnippet.Text(AgentKind.ClaudeDesktop, "AAA-BBB", spaced) + "}")!;
        Assert.Equal(spaced, (string?)o["taskfold"]!["command"]);
    }

    [Fact]
    public void Hints_AndHeadings()
    {
        Assert.Contains("claude_desktop_config.json", AgentSnippet.Hint(AgentKind.ClaudeDesktop));
        Assert.Null(AgentSnippet.Hint(AgentKind.ClaudeCode));
        foreach (var kind in AgentKinds.All) Assert.NotEmpty(AgentSnippet.Heading(kind));
    }

    [Fact]
    public void LastUsed_ReadsLikeTheDesign()
    {
        Assert.Equal("Not used yet", AgentUseText.LastUsed(null, Now, TimeZoneInfo.Utc, En));
        Assert.Equal("Used yesterday", AgentUseText.LastUsed(Now.AddDays(-1), Now, TimeZoneInfo.Utc, En));
        Assert.StartsWith("Used ", AgentUseText.LastUsed(Now.AddSeconds(-60), Now, TimeZoneInfo.Utc, En));
        Assert.DoesNotContain("yesterday", AgentUseText.LastUsed(Now.AddSeconds(-60), Now, TimeZoneInfo.Utc, En));
        Assert.EndsWith("Nov", AgentUseText.LastUsed(Now.AddDays(-5), Now, TimeZoneInfo.Utc, En));
    }

    static AgentActivityEntry Entry(AgentActivityKind kind, string title = "Send invoices", Dictionary<string, string>? before = null, Dictionary<string, string>? after = null, string? summary = null)
        => new(Guid.NewGuid(), "7Q4-K2M", "Claude", Now, kind, "t", title, before, after, summary);

    static AgentActivityLine Line(AgentActivityEntry entry, DateOnly? today = null)
        => AgentActivityLine.Make(entry, id => id == "work" ? "Work" : "?", today ?? new DateOnly(2026, 12, 1), En);

    [Fact]
    public void Sentences_NameTheTaskInMediumWeight()
    {
        Assert.Equal("Completed Send invoices", Line(Entry(AgentActivityKind.Completed)).Plain);
        Assert.Equal("✓", Line(Entry(AgentActivityKind.Completed)).Glyph);
        Assert.Equal(["Send invoices"], Line(Entry(AgentActivityKind.Completed)).Pieces.Where(p => p.IsTitle).Select(p => p.Text));
        Assert.Equal("Reopened Send invoices", Line(Entry(AgentActivityKind.Reopened)).Plain);
        Assert.Equal("Added Book the venue to Work", Line(Entry(AgentActivityKind.Added, "Book the venue", after: new() { ["project"] = "work" })).Plain);
        Assert.Equal("Added Fix the test to Inbox", Line(Entry(AgentActivityKind.Added, "Fix the test", after: new() { ["project"] = "inbox" })).Plain);
        Assert.Equal("+", Line(Entry(AgentActivityKind.Added, "A", after: new() { ["project"] = "work" })).Glyph);
        var rename = Line(Entry(AgentActivityKind.Changed, "Q1 plan, first draft", new() { ["title"] = "Q1 plan" }, new() { ["title"] = "Q1 plan, first draft" }));
        Assert.Equal("Renamed Q1 plan to Q1 plan, first draft", rename.Plain);
        Assert.Equal("✎", rename.Glyph);
        Assert.Equal("Set Send invoices to P2", Line(Entry(AgentActivityKind.Changed, before: new() { ["priority"] = "4" }, after: new() { ["priority"] = "2" })).Plain);
        Assert.Equal("Moved Send invoices to Work", Line(Entry(AgentActivityKind.Changed, before: new() { ["project"] = "inbox" }, after: new() { ["project"] = "work" })).Plain);
        Assert.Equal("Edited the notes of Send invoices", Line(Entry(AgentActivityKind.Changed, before: new() { ["notes"] = "a" }, after: new() { ["notes"] = "b" })).Plain);
        Assert.Equal("Changed Send invoices (notes, priority)", Line(Entry(AgentActivityKind.Changed, before: new() { ["priority"] = "4", ["notes"] = "" }, after: new() { ["priority"] = "1", ["notes"] = "x" })).Plain);
        Assert.Equal("Read 42 tasks in Today, Work and Writing", Line(Entry(AgentActivityKind.Read, summary: "Read 42 tasks in Today, Work and Writing")).Plain);
    }

    [Fact]
    public void AMove_ShowsBothDays()
    {
        var entry = Entry(AgentActivityKind.Changed, "Review the Q4 numbers", new() { ["due"] = "2026-12-03" }, new() { ["due"] = "2026-12-04" });
        var line = Line(entry, new DateOnly(2026, 11, 23));
        Assert.StartsWith("Moved Review the Q4 numbers from ", line.Plain);
        Assert.Contains(" to ", line.Plain);
        Assert.Equal("↦", line.Glyph);
        Assert.Equal("Moved Review the Q4 numbers from Thu 3 Dec to Fri 4 Dec", line.Plain);
        Assert.Equal("Set Send invoices to today", Line(Entry(AgentActivityKind.Changed, before: new() { ["due"] = "" }, after: new() { ["due"] = "2026-12-01" })).Plain);
        Assert.Equal("Removed the date from Send invoices", Line(Entry(AgentActivityKind.Changed, before: new() { ["due"] = "2026-12-01" }, after: new() { ["due"] = "" })).Plain);
    }

    [Fact]
    public void SessionHeader_CountsChanges()
    {
        var start = new DateTimeOffset(2026, 12, 1, 10, 41, 0, TimeSpan.Zero);
        var entries = new[]
        {
            new AgentActivityEntry(Guid.NewGuid(), "a", "Claude", start, AgentActivityKind.Added, "1", "One"),
            new AgentActivityEntry(Guid.NewGuid(), "a", "Claude", start.AddSeconds(119), AgentActivityKind.Completed, "2", "Two"),
            new AgentActivityEntry(Guid.NewGuid(), "a", "Claude", start.AddSeconds(60), AgentActivityKind.Read, summary: "Read 1 task in Today"),
        };
        var session = new AgentActivityLog(entries).Sessions()[0];
        var text = AgentSessionText.Span(session, start.AddHours(1), TimeZoneInfo.Utc, En);
        Assert.StartsWith("Today ", text);
        Assert.EndsWith(" · 2 changes", text);
        Assert.EndsWith("no changes", AgentSessionText.Span(new AgentActivityLog([entries[2]]).Sessions()[0], start, TimeZoneInfo.Utc, En));
        Assert.StartsWith("Yesterday ", AgentSessionText.Span(session, start.AddDays(1), TimeZoneInfo.Utc, En));
    }
}
