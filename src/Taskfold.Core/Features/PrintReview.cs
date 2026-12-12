using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Paper sizes of the print review (Swift <c>TaskPrintRenderer.Paper</c>).</summary>
public enum PrintPaper
{
    /// <summary>A4, 210 x 297 mm.</summary>
    A4,
    /// <summary>US Letter, 8.5 x 11 in.</summary>
    Letter,
}

/// <summary>The options of the print review: paper, notes and checklists (Swift <c>TaskPrintRenderer.Options</c>).</summary>
public sealed record PrintLayout(PrintPaper Paper = PrintPaper.A4, bool Notes = true, bool Checklists = true)
{
    /// <summary>The paper's name as the Mac shows it.</summary>
    public static string PaperName(PrintPaper paper) => paper == PrintPaper.A4 ? "A4" : "US Letter";
}

/// <summary>
/// The pure parts of the print review: the printable page (with the chosen paper size and formatted notes), a page estimate, the note document for a
/// pinned note and file names. The Mac lays out a PDF itself; here the browser's print engine paginates, so the page count is an estimate.
/// </summary>
public static class PrintReview
{
    /// <summary>Most pages a document may run to (the Mac refuses more).</summary>
    public const int MaximumPages = 500;

    /// <summary>The document of a pinned note: one note, printed as formatted text without task details (Swift <c>PinnedNotesView.preparePrint</c>).</summary>
    public static PrintDocument NoteDocument(JsonObject task)
        => PrintDocument.Capture(task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"), "Pinned note", [("", [task])], [], [], noteOnly: true);

    /// <summary>Whether the note still matches the one that was reviewed.</summary>
    public static bool IsCurrent(JsonObject? live, JsonObject captured) => PrintDocument.MatchesSource(live, captured);

    /// <summary>The items shown for a layout: checklists (subtasks) only when asked for.</summary>
    public static IEnumerable<PrintItem> Visible(PrintGroup group, PrintLayout layout) => group.Items.Where(i => i.Depth == 0 || layout.Checklists);

    /// <summary>True when the note text of an item is printed for this layout.</summary>
    public static bool ShowsNotes(PrintDocument document, PrintLayout layout) => document.NoteOnly || layout.Notes;

    /// <summary>"3 tasks" or "1 note" (Swift <c>PrintReviewView.itemLabel</c>).</summary>
    public static string ItemLabel(PrintDocument document)
    {
        var n = document.Count;
        return n + " " + (document.NoteOnly ? n == 1 ? "note" : "notes" : n == 1 ? "task" : "tasks");
    }

    /// <summary>"About 2 pages". Throws <see cref="FeatureFailure"/> past 500 pages.</summary>
    public static string PageLabel(PrintDocument document, PrintLayout layout)
    {
        var pages = EstimatePages(document, layout);
        return "About " + pages + (pages == 1 ? " page" : " pages");
    }

    /// <summary>A line-count estimate of the pages the browser will print.</summary>
    public static int EstimatePages(PrintDocument document, PrintLayout layout)
    {
        var perLine = layout.Paper == PrintPaper.A4 ? 92 : 88;
        var perPage = layout.Paper == PrintPaper.A4 ? 50.0 : 47.0;
        double lines = 3.5;
        if (document.Groups.All(g => g.Items.Count == 0)) lines += 1;
        foreach (var group in document.Groups.Where(g => g.Items.Count > 0))
        {
            if (group.Title.Length > 0) lines += 2;
            foreach (var item in Visible(group, layout))
            {
                var width = perLine - Math.Min(6, item.Depth) * 2;
                if (!document.NoteOnly)
                {
                    lines += 1.4;
                    if (item.Metadata.Length > 0) lines += 1;
                }
                if (ShowsNotes(document, layout) && item.Notes.Length > 0)
                    lines += NoteMarkup.PlainText(item.Notes).Split('\n').Sum(l => Math.Max(1, (int)Math.Ceiling(l.Length / (double)width))) + .4;
                lines += .4;
            }
        }
        var pages = Math.Max(1, (int)Math.Ceiling(lines / perPage));
        if (pages > MaximumPages) throw new FeatureFailure("This document exceeds 500 pages. Choose a smaller selection.");
        return pages;
    }

    /// <summary>A file name for the document (letters, digits, spaces and hyphens, at most 70; "Taskfold" when nothing is left).</summary>
    public static string FileName(string title)
    {
        var value = new string(title.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-').Take(70).ToArray()).Trim();
        return value.Length == 0 ? "Taskfold" : value;
    }

    static string E(string s) => WebUtility.HtmlEncode(s);

    static string Spans(NoteInline inline)
    {
        var sb = new StringBuilder();
        foreach (var span in inline.Spans)
        {
            var text = E(span.Text);
            if (span.Style.HasFlag(NoteSpanStyle.Code)) text = "<code>" + text + "</code>";
            if (span.Style.HasFlag(NoteSpanStyle.Bold)) text = "<strong>" + text + "</strong>";
            if (span.Style.HasFlag(NoteSpanStyle.Italic)) text = "<em>" + text + "</em>";
            if (span.Style.HasFlag(NoteSpanStyle.Strikethrough)) text = "<s>" + text + "</s>";
            sb.Append(text);
            // Paper has no links to follow, so the destination is printed after the words, as the Mac does.
            if (span.Link is { Length: > 0 } link) sb.Append(" <span class=\"url\">(").Append(E(link)).Append(")</span>");
        }
        return sb.ToString();
    }

    /// <summary>A note as HTML: headings, lists, quotes and code keep their shape; text that cannot be formatted prints as written.</summary>
    public static string NoteHtml(string raw, int indent = 0)
    {
        if (raw.Length == 0) return "";
        var document = NoteMarkup.Document(raw);
        var pad = $"margin-left:{indent}px";
        if (document.OriginalOnly) return $"<div class=\"notes plain\" style=\"{pad}\">{E(raw)}</div>";
        var sb = new StringBuilder($"<div class=\"notes\" style=\"{pad}\">");
        foreach (var block in document.Blocks)
        {
            var kind = block.Kind;
            var inline = kind.Type is NoteBlockType.Code or NoteBlockType.Divider or NoteBlockType.Space ? null : Spans(NoteMarkup.Inline(block.Text));
            var depth = $"style=\"margin-left:{block.Depth * 8}px\"";
            switch (kind.Type)
            {
                case NoteBlockType.Heading: sb.Append(kind.Level <= 2 ? "<h3>" : "<h4>").Append(inline).Append(kind.Level <= 2 ? "</h3>" : "</h4>"); break;
                case NoteBlockType.Bullet: sb.Append($"<div class=\"li\" {depth}>• ").Append(inline).Append("</div>"); break;
                case NoteBlockType.Numbered: sb.Append($"<div class=\"li\" {depth}>").Append(E(kind.Marker)).Append(' ').Append(inline).Append("</div>"); break;
                case NoteBlockType.Quote: sb.Append("<blockquote>").Append(inline).Append("</blockquote>"); break;
                case NoteBlockType.Code: sb.Append("<pre>").Append(E(block.Text)).Append("</pre>"); break;
                case NoteBlockType.Divider: sb.Append("<hr>"); break;
                case NoteBlockType.Space: sb.Append("<div class=\"gap\"></div>"); break;
                default: sb.Append("<p>").Append(inline).Append("</p>"); break;
            }
        }
        return sb.Append("</div>").ToString();
    }

    /// <summary>The printable page for the review: paper size, formatted notes and the chosen content.</summary>
    public static string Html(PrintDocument document, PrintLayout layout)
    {
        var paper = layout.Paper == PrintPaper.A4 ? "A4" : "letter";
        var sb = new StringBuilder("<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"><title>").Append(E(document.Title)).Append("</title>")
            .Append("<style>@page{size:").Append(paper).Append(";margin:16mm}")
            .Append("body{font:11.5pt 'Segoe UI',-apple-system,sans-serif;color:#1f1f1f;margin:0}")
            .Append("h1{font-size:26pt;margin:0 0 .15em}h2{color:#c70f3d;font-size:14pt;margin:1.2em 0 .4em;break-after:avoid}")
            .Append(".sub{color:#666;font-size:10pt;margin-bottom:1.2em}.meta{color:#666;font-size:9.5pt;margin-left:15px}")
            .Append(".item{margin:.55em 0;break-inside:avoid-page}.item>strong{font-size:12.5pt}")
            .Append(".notes{margin-top:.25em}.notes.plain{white-space:pre-wrap}.notes p{margin:.2em 0}.notes h3{font-size:14pt;margin:.7em 0 .2em}.notes h4{font-size:12pt;margin:.6em 0 .2em}")
            .Append(".notes .li{margin:.1em 0}.notes blockquote{margin:.2em 0;padding-left:10px;border-left:2px solid #ccc;color:#444}")
            .Append(".notes pre,.notes code{font-family:Consolas,monospace;font-size:10pt}.notes pre{white-space:pre-wrap;margin:.3em 0}.notes hr{border:0;border-top:1px solid #bbb}.gap{height:.5em}.url{color:#666}")
            .Append("</style></head><body>\n")
            .Append("<h1>").Append(E(document.Title)).Append("</h1><div class=\"sub\">").Append(E(document.Subtitle)).Append("</div>\n");
        if (document.Groups.All(g => g.Items.Count == 0)) sb.Append("<p>No matching tasks</p>\n");
        foreach (var group in document.Groups.Where(g => g.Items.Count > 0))
        {
            if (group.Title.Length > 0) sb.Append("<h2>").Append(E(group.Title)).Append("</h2>\n");
            foreach (var item in Visible(group, layout))
            {
                var inset = Math.Min(6, item.Depth) * 12;
                sb.Append($"<div class=\"item\" style=\"margin-left:{inset}px\">");
                if (!document.NoteOnly)
                {
                    sb.Append("<strong>").Append(item.Completable ? item.Completed ? "☑ " : "☐ " : "").Append(E(item.Title)).Append("</strong>");
                    if (item.Metadata.Length > 0) sb.Append("<div class=\"meta\">").Append(E(item.Metadata)).Append("</div>");
                }
                if (ShowsNotes(document, layout)) sb.Append(NoteHtml(item.Notes, document.NoteOnly ? 0 : inset + 15));
                sb.Append("</div>\n");
            }
        }
        return sb.Append("</body></html>\n").ToString();
    }
}
