using System.Globalization;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

public class AgentDraftTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    static readonly string[] Candidates = ["inbox", "work", "writing"];

    [Theory]
    [InlineData(AgentActivityKind.Added, "Added by Claude")]
    [InlineData(AgentActivityKind.Changed, "Changed by Claude")]
    [InlineData(AgentActivityKind.Completed, "Completed by Claude")]
    [InlineData(AgentActivityKind.Reopened, "Reopened by Claude")]
    [InlineData(AgentActivityKind.Read, "By Claude")]
    public void AttributionMarksNameTheAgentAndTheChange(AgentActivityKind kind, string expected)
        => Assert.Equal(expected, AgentLabels.Attribution(new AgentAttribution("7Q4-K2M", "Claude", kind, Now)));

    [Fact]
    public void NewDraft_HasTheDefaultsOfTheMac()
    {
        var d = new AgentDraft(Candidates);
        Assert.Equal("Claude Desktop", d.Name);
        Assert.Equal(new[] { AutomationScope.Read, AutomationScope.Create }.ToHashSet(), d.Scopes);
        Assert.False(d.IncludeNotes); Assert.False(d.IncludeShared);
        var c = d.ToConnection("7Q4-K2M", null, Candidates, Now);
        Assert.True(c.ProjectLimit.IsAll);
        Assert.Equal(Now, c.CreatedAt);
    }

    [Fact]
    public void TheNameFollowsTheKind_UntilItWasChangedByHand()
    {
        var d = new AgentDraft(Candidates);
        d.ChangeKind(AgentKind.ClaudeCode);
        Assert.Equal("Claude Code", d.Name);
        d.Name = "Work laptop"; d.ChangeKind(AgentKind.Other);
        Assert.Equal("Work laptop", d.Name); Assert.Equal(AgentKind.Other, d.Kind);
    }

    [Fact]
    public void AllProjectsTicked_MeansAllProjects_AndAFewMeansALimit()
    {
        var d = new AgentDraft(Candidates);
        d.Projects.Remove("writing");
        var limited = d.ToConnection("7Q4-K2M", null, Candidates, Now);
        Assert.False(limited.ProjectLimit.IsAll);
        Assert.Equal(new[] { "inbox", "work" }.ToHashSet(), limited.ProjectLimit.Ids!.ToHashSet());
        Assert.True(limited.ProjectLimit.Allows(null)); Assert.False(limited.ProjectLimit.Allows("writing"));
        Assert.Equal(new[] { "inbox", "work" }.ToHashSet(), new AgentDraft(limited, Candidates).Projects);
    }

    [Fact]
    public void Editing_KeepsHistory_AndNeverGrantsDelete()
    {
        var existing = new AgentConnection("7Q4-K2M", "Claude", AgentKind.ClaudeDesktop, createdAt: Now.AddDays(-3), lastUsedAt: Now.AddDays(-1), paused: true);
        var d = new AgentDraft(existing, Candidates);
        d.Scopes.Add(AutomationScope.Delete); d.Scopes.Add(AutomationScope.Update); d.IncludeNotes = true;
        var edited = d.ToConnection("7Q4-K2M", existing, Candidates, Now);
        Assert.DoesNotContain(AutomationScope.Delete, edited.Scopes);
        Assert.Contains(AutomationScope.Update, edited.Scopes);
        Assert.Equal(existing.CreatedAt, edited.CreatedAt); Assert.Equal(existing.LastUsedAt, edited.LastUsedAt); Assert.True(edited.Paused);
    }

    [Fact]
    public void Labels_MatchTheMac()
    {
        Assert.Equal("1 hour", AgentLabels.Hours(1)); Assert.Equal("6 hours", AgentLabels.Hours(6)); Assert.Equal("24 hours", AgentLabels.Hours(24));
        Assert.Equal("3 days", AgentLabels.Hours(72)); Assert.Equal("7 days", AgentLabels.Hours(168)); Assert.Equal("30 hours", AgentLabels.Hours(30));
        Assert.Equal([5, 10, 12, 25, 50], AgentLabels.Options(AgentLabels.Thresholds, 12));
        Assert.Equal([5, 10, 25, 50], AgentLabels.Options(AgentLabels.Thresholds, 10));
        Assert.Equal(["Read", "Add", "Change", "Complete"], AgentConnection.GrantableScopes.Select(AgentLabels.Pill));
        Assert.Contains("Taskfold sends nothing anywhere", AgentLabels.HelpText);
    }

    [Fact]
    public void Summary_ListsProjectsNotesAndShared()
    {
        string? Name(string id) => id switch { "work" => "Work", "writing" => "Writing", _ => null };
        var all = new AgentConnection("A", "X", AgentKind.Other, createdAt: Now);
        Assert.Equal("All projects · no notes", AgentLabels.Summary(all, Name));
        var some = new AgentConnection("A", "X", AgentKind.Other, projectLimit: AgentProjectLimit.Only(["inbox", "writing", "work"]), includeNotes: true, includeShared: true, createdAt: Now);
        Assert.Equal("Inbox, Work, Writing · notes · shared projects", AgentLabels.Summary(some, Name));
        Assert.Equal("No projects", AgentLabels.Summary(new AgentConnection("A", "X", AgentKind.Other, projectLimit: AgentProjectLimit.Only([]), createdAt: Now), Name).Split(" · ")[0]);
    }

    [Fact]
    public void PausedText_AndAddedBy()
    {
        var c = new AgentConnection("A", "X", AgentKind.Other, createdAt: Now, lastUsedAt: Now);
        Assert.Equal("Paused", AgentLabels.PausedText(c, Now.AddDays(2)));
        Assert.Equal("Paused · not used for 30 days", AgentLabels.PausedText(c, Now.AddDays(31)));
        var time = new DateTimeOffset(2026, 12, 1, 10, 41, 0, TimeSpan.Zero);
        Assert.Equal("Added by Claude · 10:41", AgentLabels.AddedBy("Claude", time, TimeZoneInfo.Utc, CultureInfo.GetCultureInfo("en-GB")));
    }

    [Fact]
    public void Candidates_AreTheInboxAndUnsharedProjects()
    {
        var snapshot = new Snapshot();
        snapshot.Rows("projects").Add(new JsonObject { ["id"] = "p1", ["name"] = "Work", ["user_id"] = "u", ["is_archived"] = false, ["position"] = 1.0 });
        snapshot.Rows("projects").Add(new JsonObject { ["id"] = "p2", ["name"] = "Team", ["user_id"] = "u", ["team_id"] = "t", ["is_archived"] = false, ["position"] = 2.0 });
        snapshot.Rows("projects").Add(new JsonObject { ["id"] = "p3", ["name"] = "Old", ["user_id"] = "u", ["is_archived"] = true, ["position"] = 3.0 });
        var ws = new MemoryAgentWorkspace(snapshot, "u");
        Assert.Equal(["inbox", "p1"], AgentProjectPicks.Candidates(ws));
    }
}
