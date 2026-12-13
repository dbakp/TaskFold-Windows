using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class PinnedNotesTests
{
    const string Account = "11111111-1111-4111-8111-111111111111";
    const string Other = "22222222-2222-4222-8222-222222222222";
    const string Id = "33333333-3333-4333-8333-333333333333";

    static JsonObject Task(string id, string text = "Instructions\nKeep all the details.", bool done = false)
        => new() { ["id"] = id, ["user_id"] = Account, ["title"] = "Reference", ["description"] = text, ["completed"] = done };

    static JsonObject Pin(string id, string? user = null)
        => new() { ["id"] = PinnedNotes.Key(id), ["user_id"] = user ?? Account, ["ids"] = new JsonArray(id) };

    [Fact]
    public void RegistryLookupPreservesFirstMatchAndTaskIdentityRules()
    {
        var ids = new[] { "", "a", "A", "with:colon", "with|pipe", new string('x', 200), new string('x', 201), "é", "é", "👩🏽‍💻" };
        var tasks = ids.SelectMany(id => { var first = Task(id); first["title"] = "First " + id; var dup = Task(id); dup["title"] = "Later " + id; return new[] { first, dup }; }).ToList();
        foreach (var owner in new[] { Account, Other, "" })
            for (int variant = 0; variant < 6; variant++)
            {
                var pins = ids.SelectMany(id =>
                {
                    var malformed = Pin(id); malformed["ids"] = new JsonArray(id, id);
                    return variant switch
                    {
                        0 => new[] { Pin(id) },
                        1 => new[] { Pin(id, Other), Pin(id) },
                        2 => new[] { malformed, Pin(id) },
                        3 => new[] { Pin(id), malformed, Pin(id, Other) },
                        4 => new[] { new JsonObject { ["id"] = "scope:" + id, ["user_id"] = Account }, Pin(id) },
                        _ => Array.Empty<JsonObject>(),
                    };
                }).ToList();
                // The single-pin reader is the independent legacy oracle.
                List<JsonObject> Oracle(List<JsonObject> p) { var seen = new HashSet<string>(); return tasks.Where(t => seen.Add(t.Id()) && PinnedNotes.Contains(t.Id(), p, owner)).ToList(); }
                Assert.Equal(Oracle(pins), PinnedNotes.Tasks(tasks, pins, owner));
                var reversed = Enumerable.Reverse(pins).ToList();
                Assert.Equal(Oracle(reversed), PinnedNotes.Tasks(tasks, reversed, owner));
            }
    }

    [Fact]
    public void LargeUnrelatedOrderingRegistryKeepsOnlyExplicitPins()
    {
        var rows = Enumerable.Range(0, 5000).Select(i => new JsonObject { ["id"] = $"task-{i}", ["title"] = $"Task {i}", ["description"] = $"Private {i}" }).ToList();
        var pins = Enumerable.Range(0, 5000).Select(i => new JsonObject { ["id"] = $"group:project:section-{i}", ["user_id"] = Account, ["ids"] = new JsonArray($"task-{i}") }).ToList();
        pins.Add(Pin(rows[17].Id())); pins.Add(Pin(rows[4999].Id()));
        var selected = PinnedNotes.Tasks(rows, pins, Account);
        Assert.Equal(new[] { rows[17], rows[4999] }, selected);
        Assert.Equal(new[] { rows[17].Id(), rows[4999].Id() }, PinnedNotes.Payload(rows, pins, Account).Select(p => p.Str("taskID")));
        Assert.Empty(PinnedNotes.Tasks(rows, pins, Other));
    }

    [Fact]
    public void DeletionUnpinForeignAndMalformedRegistryNeverFallBackToAnotherNote()
    {
        var wrong = Pin(Id); wrong["ids"] = new JsonArray("second");
        Assert.False(PinnedNotes.Contains(Id, new[] { wrong, Pin(Id) }, Account));
        Assert.False(PinnedNotes.Contains(Id, new[] { Pin(Id, Other) }, Account));
        Assert.Empty(PinnedNotes.Payload(new[] { Task(Id), Task("second") }, new[] { Pin(Id), Pin("second") }, ""));
    }

    [Fact]
    public void UnicodeNewlinesAndBothBoundsPreserveCanonicalFullText()
    {
        var text = string.Concat(Enumerable.Repeat("👩🏽‍💻 café\r\n", 1500));
        var row = Task(Id, text);
        var note = PinnedNotes.Payload(new[] { row }, new[] { Pin(Id) }, Account).Single();
        var shown = note.Str("text")!;
        Assert.True(NoteTestHelpers.Graphemes(shown) <= 1200); Assert.True(NoteTestHelpers.Bytes(shown).Length <= 6000);
        Assert.True(note.Bool("truncated")); Assert.DoesNotContain("\r", shown, StringComparison.Ordinal); Assert.Equal(text, row.Str("description"));
        var huge = PinnedNotes.Excerpt("a" + new string('́', 8000), 1200, 6000);
        Assert.Equal("", huge.Text); Assert.True(huge.Truncated);
        var blank = PinnedNotes.Payload(new[] { Task(Id, "") }, new[] { Pin(Id) }, Account).Single();
        Assert.Equal("", blank.Str("text"));
    }

    [Fact]
    public void IndependentPinRowsAndUnpinDoNotModifyNotesOrOtherPins()
    {
        var tasks = new List<JsonObject> { Task(Id), Task("second") };
        var first = PinnedNotes.Change(Id, true, new List<JsonObject>(), Account)!;
        var second = PinnedNotes.Change("second", true, new List<JsonObject>(), Account)!;
        Assert.NotEqual(first.RecordId, second.RecordId);
        Assert.Equal("view_orders", first.Table); Assert.Equal(Mutation.Post, first.Method);
        var pins = new List<JsonObject> { first.Fields.Clone(), second.Fields.Clone() };
        Assert.Equal(2, PinnedNotes.Tasks(tasks, pins, Account).Count);
        var remove = PinnedNotes.Change(Id, false, pins, Account)!;
        Assert.Equal(Mutation.Delete, remove.Method); Assert.Equal(first.RecordId, remove.RecordId);
        pins.RemoveAll(p => p.Id() == remove.RecordId);
        Assert.Equal("Instructions\nKeep all the details.", tasks[0].Str("description"));
        Assert.True(PinnedNotes.Contains("second", pins, Account));
        Assert.Null(PinnedNotes.Change("second", true, pins, Account));
        Assert.Null(PinnedNotes.Change("second", true, pins, ""));
        Assert.Null(PinnedNotes.Change("second", false, new[] { Pin("second", Other) }, Account));
    }

    [Fact]
    public void UntouchedSelectionFollowsSyncAndFirstTapCapturesTheVisibleState()
    {
        var selection = new PinnedNoteSelection();
        Assert.Null(selection.Desired); Assert.Null(selection.Change);
        // The task was unpinned when the editor opened; it became pinned before this tap.
        selection.Choose(false, current: true);
        Assert.Equal(false, selection.Change);
        // Returning to the visible original choice is an unchanged selection.
        selection.Choose(true, current: false);
        Assert.Null(selection.Change);
        var enabled = new PinnedNoteSelection(); enabled.Choose(true, current: false);
        Assert.Equal(true, enabled.Change);
    }
}
