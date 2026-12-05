using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A published audio comment as the timeline sees it (the audio features themselves are not ported).</summary>
public sealed record TimelineAudio(string Id, string Account, string TaskId, string Generation, string? Project, string PublishedAt);

/// <summary>
/// One row of a task's discussion: text or audio, merged by original event time. Text sorts by creation (edits do not move it),
/// audio by publication; ties order by the entry id, which carries its medium so equal UUIDs never collide.
/// </summary>
public sealed record ConversationTimelineEntry(string Id, string Medium, string Timestamp, SharedComment? Text, TimelineAudio? Audio)
{
    /// <summary>Wraps a comment (<c>text:{id}</c>).</summary>
    public static ConversationTimelineEntry OfText(SharedComment c) => new("text:" + c.Id, "text", c.Row.StrOr("created_at"), c, null);

    /// <summary>Wraps an audio comment (<c>audio:{id}</c>).</summary>
    public static ConversationTimelineEntry OfAudio(TimelineAudio a) => new("audio:" + a.Id.ToLowerInvariant(), "audio", a.PublishedAt, null, a);

    /// <summary>
    /// Merges independently authorised pages for one task incarnation: removed text and anything for another task, generation,
    /// project or (audio) account is dropped; the rest is ordered by instant (microseconds preserved), then id.
    /// </summary>
    public static List<ConversationTimelineEntry> Merge(IEnumerable<SharedComment> text, IEnumerable<TimelineAudio> audio, string account, string taskId, string generation, string project)
    {
        taskId = taskId.ToLowerInvariant(); generation = generation.ToLowerInvariant(); project = project.ToLowerInvariant(); account = account.ToLowerInvariant();
        var entries = text.Where(t => !t.IsDeleted && t.TaskId == taskId && t.TaskGeneration == generation && t.ProjectId == project).Select(OfText).ToList();
        entries.AddRange(audio.Where(a => a.Account.ToLowerInvariant() == account && a.TaskId.ToLowerInvariant() == taskId
            && a.Generation.ToLowerInvariant() == generation && (a.Project ?? "").ToLowerInvariant() == project).Select(OfAudio));
        var keyed = entries.Select(e => (Entry: e, Instant: SharedWire.Instant(e.Timestamp) ?? (DateTimeOffset.MinValue, ""))).ToList();
        keyed.Sort((l, r) =>
        {
            var c = SharedWire.Compare(l.Instant, r.Instant);
            return c != 0 ? c : string.CompareOrdinal(l.Entry.Id, r.Entry.Id);
        });
        return keyed.Select(k => k.Entry).ToList();
    }
}
