using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class ConversationTimelineTests
{
    const string Account = "ce310000-0000-4000-8000-000000000001", Task = "ce310000-0000-4000-8000-000000000002",
        Generation = "ce310000-0000-4000-8000-000000000003", Project = "ce310000-0000-4000-8000-000000000004";

    static SharedComment Text(string stamp, string? id = null, string? updated = null, bool deleted = false, string? target = null)
        => SharedComment.TryParse(new JsonObject
        {
            ["id"] = id ?? Guid.NewGuid().ToString(), ["task_id"] = target ?? Task, ["task_generation"] = Generation, ["project_id"] = Project, ["author_id"] = Account,
            ["body"] = deleted ? "" : "Keep the café notes\nمراجعة 🪴", ["mention_ids"] = new JsonArray(), ["revision"] = 1, ["created_at"] = stamp,
            ["updated_at"] = updated ?? stamp, ["deleted_at"] = deleted ? stamp : null,
        })!;

    static TimelineAudio Audio(string stamp, string? id = null, string? reader = null, string? target = null, string? project = null)
        => new(id ?? Guid.NewGuid().ToString(), reader ?? Account, target ?? Task, Generation, project ?? Project, stamp);

    static List<ConversationTimelineEntry> Merge(IEnumerable<SharedComment> text, IEnumerable<TimelineAudio> audio, string? generation = null)
        => ConversationTimelineEntry.Merge(text, audio, Account, Task, generation ?? Generation, Project);

    static string[] Ids(IEnumerable<ConversationTimelineEntry> e) => e.Select(x => x.Id).ToArray();
    static string[] Ids(params ConversationTimelineEntry[] e) => e.Select(x => x.Id).ToArray();
    static ConversationTimelineEntry T(SharedComment c) => ConversationTimelineEntry.OfText(c);
    static ConversationTimelineEntry A(TimelineAudio a) => ConversationTimelineEntry.OfAudio(a);

    [Fact]
    public void TextAndAudioInterleaveByOriginalEventTime()
    {
        var first = Text("2026-10-28T12:00:00Z"); var middle = Audio("2026-10-28T12:01:00Z"); var last = Text("2026-10-28T12:02:00Z");
        Assert.Equal(Ids(T(first), A(middle), T(last)), Ids(Merge([last, first], [middle])));
    }

    [Fact]
    public void TextEditDoesNotMoveTheOriginalEvent()
    {
        var first = Text("2026-10-28T12:00:00Z", updated: "2026-10-28T23:00:00Z"); var second = Audio("2026-10-28T12:01:00Z");
        Assert.Equal(Ids(T(first), A(second)), Ids(Merge([first], [second])));
    }

    [Fact]
    public void MicrosecondsSurviveMillisecondTruncation()
    {
        var earlier = Text("2026-10-28T12:00:00.123455Z", "ce310000-0000-4000-8000-000000000012");
        var later = Audio("2026-10-28T12:00:00.123456Z", "ce310000-0000-4000-8000-000000000011");
        Assert.Equal(Ids(T(earlier), A(later)), Ids(Merge([earlier], [later])));
    }

    [Fact]
    public void OffsetsAndFractionWidthsRepresentEquivalentInstants()
    {
        var a = Text("2026-10-28T14:00:00.123456+02:00"); var b = Audio("2026-10-28T12:00:00.123456Z");
        var values = Ids(Merge([a], [b])); Assert.Equal(values.Order(StringComparer.Ordinal), values);
        var c = Text("2026-10-28T12:00:00.1Z"); var d = Audio("2026-10-28T12:00:00.100000+00:00");
        var tied = Ids(Merge([c], [d])); Assert.Equal(tied.Order(StringComparer.Ordinal), tied);
    }

    [Fact]
    public void EqualUuidsInDifferentMediaDoNotCollide()
    {
        var id = Guid.NewGuid().ToString();
        var a = Text("2026-10-28T12:00:00Z", id); var b = Audio("2026-10-28T12:00:00Z", id);
        var values = Merge([a], [b]);
        Assert.Equal(2, values.Count); Assert.Equal(2, values.Select(v => v.Id).Distinct().Count());
        Assert.Equal(Ids(values), Ids(Merge([a], [b])));
    }

    [Fact]
    public void WrongTaskAccountProjectAndGenerationAreExcluded()
    {
        var a = Text("2026-10-28T12:00:00Z", target: Guid.NewGuid().ToString());
        var b = Audio("2026-10-28T12:00:00Z", reader: Guid.NewGuid().ToString()); var c = Audio("2026-10-28T12:00:00Z", target: Guid.NewGuid().ToString()); var d = Audio("2026-10-28T12:00:00Z", project: Guid.NewGuid().ToString());
        Assert.Empty(Merge([a], [b, c, d]));
        Assert.Empty(Merge([Text("2026-10-28T12:00:00Z")], [Audio("2026-10-28T12:00:00Z")], Guid.NewGuid().ToString()));
    }

    [Fact]
    public void RemovedTextIsExcludedAndLiteralCaptionsUnchanged()
    {
        var removed = Text("2026-10-28T12:00:00Z", deleted: true); var a = Text("2026-10-28T12:01:00Z"); var b = Audio("2026-10-28T12:02:00Z");
        Assert.Equal(Ids(T(a), A(b)), Ids(Merge([removed, a], [b])));
        Assert.Equal(a.Body, Merge([a], [b])[0].Text!.Body);
    }

    [Fact]
    public void NewlyLoadedPagesMergeWithoutChangingExistingIdentities()
    {
        var a = Text("2026-10-28T12:01:00Z"); var b = Audio("2026-10-28T12:02:00Z"); var earlier = Text("2026-10-28T12:00:00Z"); var later = Audio("2026-10-28T12:03:00Z");
        Assert.Equal(Ids(T(earlier), T(a), A(b), A(later)), Ids(Merge([a, earlier], [later, b])));
        Assert.Equal(Ids(T(a), A(b)), Ids(Merge([a], [b])));
    }
}
