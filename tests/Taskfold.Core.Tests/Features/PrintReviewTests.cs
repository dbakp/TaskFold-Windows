using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>The print review's pure parts: paper, formatted notes, page estimate and the pinned-note document.</summary>
public class PrintReviewTests
{
    static JsonObject Task(string id, string title, params (string, JsonNode?)[] extra) => R.O(new (string, JsonNode?)[] { ("id", id), ("user_id", "u"), ("title", title), ("completed", false) }.Concat(extra).ToArray());

    static PrintDocument Doc(params JsonObject[] tasks) => PrintDocument.Capture("Today", "2 tasks", [("Group", tasks)], [], []);

    [Fact]
    public void PaperSizeIsWrittenIntoThePage()
    {
        var doc = Doc(Task("a", "Milk"));
        Assert.Contains("size:A4", PrintReview.Html(doc, new PrintLayout()));
        Assert.Contains("size:letter", PrintReview.Html(doc, new PrintLayout(PrintPaper.Letter)));
        Assert.Equal("US Letter", PrintLayout.PaperName(PrintPaper.Letter));
    }

    [Fact]
    public void NotesAndChecklistsFollowTheOptions()
    {
        var doc = PrintDocument.Capture("L", "", [("", [Task("a", "Parent", ("description", "Remember **this**"))])], [], [],
            options: new PrintOptions { Children = id => id == "a" ? [Task("b", "Child step")] : [] });
        var all = PrintReview.Html(doc, new PrintLayout());
        Assert.Contains("<strong>this</strong>", all);
        Assert.Contains("Child step", all);
        var bare = PrintReview.Html(doc, new PrintLayout(Notes: false, Checklists: false));
        Assert.DoesNotContain("Remember", bare);
        Assert.DoesNotContain("Child step", bare);
        Assert.Contains("Parent", bare);
    }

    [Fact]
    public void NotesKeepTheirFormattingAndEncodeMarkup()
    {
        var html = PrintReview.NoteHtml("# Plan\n- one\n- two\n\n> quoted <b>\n\n```\ncode & more\n```");
        Assert.Contains("<h3>Plan</h3>", html);
        Assert.Contains("• one", html);
        Assert.Contains("<blockquote>quoted &lt;b&gt;</blockquote>", html);
        Assert.Contains("<pre>code &amp; more</pre>", html);
        Assert.Equal("", PrintReview.NoteHtml(""));
    }

    [Fact]
    public void LinksPrintTheirDestination()
    {
        Assert.Contains("(https://example.com/a)", PrintReview.NoteHtml("see [docs](https://example.com/a)"));
    }

    [Fact]
    public void NoteDocumentPrintsOnlyTheNote()
    {
        var task = Task("n", "Packing list", ("description", "Passport\nCharger"));
        var doc = PrintReview.NoteDocument(task);
        Assert.True(doc.NoteOnly);
        Assert.Equal("Pinned note", doc.Subtitle);
        Assert.Equal("1 note", PrintReview.ItemLabel(doc));
        var html = PrintReview.Html(doc, new PrintLayout(Notes: false));
        Assert.Contains("Packing list", html);
        Assert.Contains("Passport", html);
        Assert.DoesNotContain("☐", html);
        Assert.True(PrintReview.IsCurrent(task.DeepClone().AsObject(), task));
        Assert.False(PrintReview.IsCurrent(null, task));
        Assert.False(PrintReview.IsCurrent(Task("n", "Packing list edited"), task));
    }

    [Fact]
    public void PageEstimateGrowsWithContentAndOptions()
    {
        var one = PrintReview.EstimatePages(Doc(Task("a", "x")), new PrintLayout());
        Assert.Equal(1, one);
        var long_ = string.Join("\n", Enumerable.Repeat("a line of the note that takes some room on the page", 200));
        var big = Doc(Task("a", "x", ("description", long_)));
        Assert.True(PrintReview.EstimatePages(big, new PrintLayout()) > 3);
        Assert.Equal(1, PrintReview.EstimatePages(big, new PrintLayout(Notes: false)));
        Assert.Equal("About 1 page", PrintReview.PageLabel(Doc(Task("a", "x")), new PrintLayout()));
    }

    [Fact]
    public void ItemLabelAndFileNameMatchTheMac()
    {
        Assert.Equal("2 tasks", PrintReview.ItemLabel(Doc(Task("a", "x"), Task("b", "y"))));
        Assert.Equal("1 task", PrintReview.ItemLabel(Doc(Task("a", "x"))));
        Assert.Equal("Week 3 - Plan", PrintReview.FileName("Week 3 - Plan: /\\*?"));
        Assert.Equal("Taskfold", PrintReview.FileName("???"));
    }
}
