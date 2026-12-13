using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class PinnedNoteCatalogTests
{
    const string Account = "11111111-1111-4111-8111-111111111111";

    static JsonObject Task(string id, string title, string? note, string? project = null, string? section = null, bool done = false)
        => new() { ["id"] = id, ["user_id"] = Account, ["title"] = title, ["description"] = note, ["completed"] = done, ["project_id"] = project ?? "", ["section_id"] = section ?? "" };

    static JsonObject Pin(string id) => new() { ["id"] = PinnedNotes.Key(id), ["user_id"] = Account, ["ids"] = new JsonArray(id) };

    static (List<JsonObject> Tasks, List<JsonObject> Pins, List<JsonObject> Projects, List<JsonObject> Sections) World() => (
        [
            Task("a", "Packing list", "**Passport**\n- Charger\n- Socks", "p1", "s1"),
            Task("b", "alpha plan", "Ideas for the offsite", null),
            Task("c", "Zebra recipe", "", "p1", done: true),
            Task("d", "Unpinned", "Not shown"),
            Task("e", "Orphan note", "Where did the project go", "missing"),
        ],
        [Pin("a"), Pin("b"), Pin("c"), Pin("e")],
        [new JsonObject { ["id"] = "p1", ["name"] = "Trips" }],
        [new JsonObject { ["id"] = "s1", ["name"] = "Summer" }]);

    [Fact]
    public void OnlyPinnedUniqueNotesAreListedSortedWithTheirLocation()
    {
        var (t, p, pr, s) = World();
        t.Add(Task("b", "alpha plan duplicate", "dup")); // an ambiguous identity is left out
        var catalog = new PinnedNoteCatalog(t, p, pr, s, Account);
        Assert.Equal(["Orphan note", "Packing list", "Zebra recipe"], catalog.Options.Select(o => o.Title));
        var packing = catalog.Options.Single(o => o.Id == "a");
        Assert.Equal("Trips / Summer", packing.Location);
        Assert.Contains("Passport", packing.Preview); Assert.DoesNotContain("**", packing.Preview, StringComparison.Ordinal);
        Assert.Equal("Project unavailable", catalog.Options.Single(o => o.Id == "e").Location);
        var zebra = catalog.Options.Single(o => o.Id == "c");
        Assert.True(zebra.Completed); Assert.Equal(PinnedNoteCatalog.EmptyPreview, zebra.Preview);
    }

    [Fact]
    public void SearchNeedsEveryWordInTitleNoteOrLocationIgnoringCaseAndAccents()
    {
        var (t, p, pr, s) = World();
        t[1]["title"] = "Alpha plän";
        var catalog = new PinnedNoteCatalog(t, p, pr, s, Account);
        Assert.Equal(4, catalog.Search("").Total);
        Assert.Equal(["a"], catalog.Search("passport trips").Options.Select(o => o.Id));
        Assert.Equal(["b"], catalog.Search("ALPHA plan").Options.Select(o => o.Id));
        Assert.Empty(catalog.Search("passport zebra").Options);
        Assert.Equal(2, catalog.Search("", 2).Options.Count); Assert.Equal(4, catalog.Search("", 2).Total);
    }

    [Fact]
    public void CurrentIsNullOnceTheNoteIsUnpinnedOrDuplicated()
    {
        var (t, p, _, _) = World();
        Assert.NotNull(PinnedNoteCatalog.Current("a", t, p, Account));
        Assert.Null(PinnedNoteCatalog.Current("d", t, p, Account));
        t.Add(Task("a", "twin", "x"));
        Assert.Null(PinnedNoteCatalog.Current("a", t, p, Account));
    }
}
