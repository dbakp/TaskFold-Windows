using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using TaskAlias = System.Threading.Tasks.Task;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Taskfold.App.Services;
using Taskfold.App.Views.Data;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Image comments (paste, thumbnail, preview) and the print review dialog, against the fixture workspace with every output replaced by a recorder.</summary>
internal static class CommentImagePrintTests
{
    public static void Run()
    {
        Group("comment-images", CommentImageFlow);
        Group("comment-images", PreviewWindow);
        Group("print-review", ReviewOptions);
        Group("print-review", NotePrint);
        Group("print-review", ChangedSource);
    }

    static void Click(Control root, Func<Button, bool> which) { All<Button>(root).First(which).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(); }
    static Button? Tagged(Control root, string tag) => First<Button>(root, b => b.Tag as string == tag);
    static int Comments(AppHost host, string id) => host.Find("tasks", id)?["comments"]?.AsArray().Count ?? 0;

    static void CommentImageFlow()
    {
        var host = Filled(Fixtures.AddPlanning);
        var id = DetailFixtures.RichTask(host);
        var window = DetailFixtures.Preview(id, null, true, 1900);
        window.Show(); Pump(8);
        var view = First<TaskDetailView>(window)!;
        var before = Comments(host, id);
        var toasts = new List<string>();
        var oldToast = Shell.Toast;
        Shell.Toast = toasts.Add;
        try
        {
            var png = FixtureImage.Png(320, 200);
            Check(view.AttachCommentImage(new CommentImageData(png, CommentImages.PastedName(), "image/png")), "a pasted image is accepted");
            Check(Until(() => Comments(host, id) == before + 1), "it becomes a new comment on the task");
            var comment = host.Find("tasks", id)!["comments"]!.AsArray().Last()!.AsObject();
            var attachment = CommentImages.AttachmentOf(comment);
            Check(attachment is not null && attachment.StrOr("name").StartsWith("Pasted image ") && attachment.StrOr("name").EndsWith(".png"), "the comment carries a \"Pasted image\" attachment");
            Check(attachment!.StrOr("type") == "image/png" && attachment.StrOr("url").StartsWith("data:image/png;base64,") && attachment["size"]!.GetValue<int>() == png.Length, "stored as the Mac does: type, size and a data: URL");
            Check(comment.StrOr("text") == "" && comment.StrOr("authorName").Length > 0 && comment.StrOr("createdAt").Length > 0, "with an author and time, and no text");
            Pump(8);
            Check(Until(() => Tagged(window, "commentImage") is not null && All<Button>(window).Count(b => b.Tag as string == "commentImage") == 1), "the thread shows a thumbnail button for it");
            Check(All<Avalonia.Controls.Image>(window).Any(i => i.Source is not null && i.MaxHeight == 160), "the thumbnail is the picture, at most 160 high");
            Check(All<TextBlock>(window).Any(t => (t.Text ?? "").StartsWith("Attached Pasted image")), "a line confirms what was attached");

            // Clicking opens the preview (replaced here by a recorder), with the stored attachment.
            JsonObject? opened = null;
            CommentImageSupport.Previewer = a => { opened = a; return TaskAlias.CompletedTask; };
            Click(window, b => b.Tag as string == "commentImage");
            Check(opened is not null && opened.StrOr("name") == attachment.StrOr("name"), "clicking the thumbnail asks for the preview of that attachment");
            CommentImageSupport.Previewer = null;

            // The 5 MB limit, with the Mac's message, and nothing stored.
            var count = Comments(host, id);
            Check(!view.AttachCommentImage(new CommentImageData(new byte[CommentImages.MaximumBytes + 1], "big.png", "image/png")), "an image over 5 MB is refused");
            Check(toasts.Contains("Choose an image smaller than 5 MB.") && Comments(host, id) == count, "with the Mac's message, and no comment added");
        }
        finally { Shell.Toast = oldToast; CommentImageSupport.Previewer = null; Close(window); }
    }

    static void PreviewWindow()
    {
        var attachment = CommentImagePreviews.Attachment("staging-page.png", 1280, 800);
        var win = Show(new ImagePreviewView(attachment), 860, 640);
        var view = First<ImagePreviewView>(win)!;
        Pump(6);
        Check(view.IsFit && view.Percent > 0 && view.Percent < 100, $"a large picture opens fitted to the window ({view.Percent}%)");
        var fit = view.Percent;
        view.ZoomIn(); Pump();
        Check(!view.IsFit && view.Percent > fit, "zoom in enlarges it");
        view.ActualSize(); Pump();
        Check(view.Percent == 100, "Actual size shows it at 100%");
        view.FitToWindow(); Pump();
        Check(view.IsFit && view.Percent == fit, "Fit brings it back to the window");
        Check(All<TextBlock>(view).Any(t => (t.Text ?? "").Contains("1280 × 800")), "the name line gives the pixel size");

        var opened = new List<(string Name, byte[] Data)>();
        CommentImageSupport.Opener = (name, data) => { opened.Add((name, data)); return TaskAlias.CompletedTask; };
        try
        {
            Click(view, b => (b.Content as string) == "Open in default app");
            Check(Until(() => opened.Count == 1) && opened[0].Name == "staging-page.png" && CommentImages.TryRead(attachment, out var bytes, out _) && opened[0].Data.SequenceEqual(bytes), "Open in default app hands the original bytes and name to the system");
        }
        finally { CommentImageSupport.Opener = null; }
        Check(All<Button>(view).Any(b => (b.Content as string) == "Close"), "a Close button is there");
        Close(win);

        // The real path: a non-image attachment is not shown as a picture.
        var pdf = new JsonObject { ["id"] = "x", ["name"] = "a.pdf", ["type"] = "application/pdf", ["url"] = "data:application/pdf;base64,AAAA" };
        Check(CommentImageSupport.Decode(pdf) is null, "only images are decoded for thumbnails");

        // Through the main window the dialog really opens.
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        _ = CommentImageSupport.OpenAsync(attachment); Pump(8);
        Check(OpenDialogs().Any(w => w.Content is ImagePreviewView), "an image attachment opens in the preview window");
        CloseDialogs(); Close(main);
    }

    static Window OpenReview(AppHost host, PrintDocument? document = null)
    {
        _ = PrintExport.PrintAsync(); Pump(8);
        return OpenDialogs().First(w => w.Content is PrintReviewView);
    }

    static void ReviewOptions()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var pages = new List<string>(); var saved = new List<(string Name, string Ext, byte[] Bytes)>();
        PrintOutputs.OpenPage = html => { pages.Add(html); return TaskAlias.CompletedTask; };
        PrintOutputs.SaveFile = (name, ext, kind, bytes) => { saved.Add((name, ext, bytes)); return TaskAlias.FromResult(true); };
        try
        {
            var dialog = OpenReview(host);
            var view = (PrintReviewView)dialog.Content!;
            Check(view.Summary is { } s && s.StartsWith("About ") && s.Contains("page") && s.Contains("task"), "the review shows an estimate of pages and the task count (" + view.Summary + ")");
            Check(view.Layout == new PrintLayout(), "it starts with A4, notes and checklists on");
            Check(Tagged(view, "printNow") is not null && Tagged(view, "printSavePage") is not null && Tagged(view, "printCsv") is not null, "Print, Save as web page and Export CSV are offered for a list");
            Check(Tagged(view, "printPage") is null && All<Border>(view).Any(b => b.Tag as string == "printPage"), "a page preview is drawn");

            Click(view, b => b.Tag as string == "printNow");
            Check(Until(() => pages.Count == 1) && pages[0].Contains("size:A4") && pages[0].Contains("Stand-up notes"), "Print opens the page with A4 paper");
            Check(view.Status!.StartsWith("Opened in your browser"), "and says where to print");

            view.SetPaper(PrintPaper.Letter); Pump(4);
            Check(view.Layout.Paper == PrintPaper.Letter && All<ComboBox>(view).Any(c => c.SelectedIndex == 1), "the paper size can be changed to US Letter");
            _ = view.PrintAsync(); Check(Until(() => pages.Count == 2) && pages[1].Contains("size:letter"), "and the printed page follows it");

            var withNotes = PrintReview.Html(((PrintReviewView)dialog.Content).Layout.Notes ? PrintExport.Capture() : PrintExport.Capture(), new PrintLayout());
            view.SetNotes(false); view.SetChecklists(false); Pump(4);
            Check(!view.Layout.Notes && !view.Layout.Checklists, "notes and checklists can be switched off");
            _ = view.PrintAsync(); Check(Until(() => pages.Count == 3), "printing again");
            Check(pages[2].Length < withNotes.Length && !pages[2].Contains("Tighten the hero headline"), "leaves the notes and checklist items out of the page");

            _ = view.ExportCsvAsync(); Check(Until(() => saved.Count == 1), "Export CSV saves a file");
            var csv = Encoding.UTF8.GetString(saved[0].Bytes);
            Check(saved[0].Ext == "csv" && csv.StartsWith("\"Taskfold format\"") && csv.Contains("Stand-up notes") && !csv.Contains("Tighten the hero headline"), "a Taskfold CSV honouring the options");
            _ = view.SavePageAsync(); Check(Until(() => saved.Count == 2) && saved[1].Ext == "html" && Encoding.UTF8.GetString(saved[1].Bytes).StartsWith("<!DOCTYPE html>"), "Save as web page writes the same HTML");
            Check(view.Status == "Page saved", "and reports it");
        }
        finally { PrintOutputs.OpenPage = null; PrintOutputs.SaveFile = null; CloseDialogs(); Close(main); }
    }

    static void NotePrint()
    {
        var host = Filled(Fixtures.AddPlanning);
        var id = Views.Detail.NoteFixtures.PinnedNotes(host);
        var main = Main(host, "today");
        var pages = new List<string>();
        PrintOutputs.OpenPage = html => { pages.Add(html); return TaskAlias.CompletedTask; };
        try
        {
            var reader = new PinnedNotesView(id);
            var shown = Show(reader, 560, 700); Pump(6);
            Check(All<Button>(reader).Any(b => (b.Content as string) == "Print note…"), "a pinned note has a Print note… button");
            Click(reader, b => (b.Content as string) == "Print note…"); Pump(8);
            var dialog = OpenDialogs().FirstOrDefault(w => w.Content is PrintReviewView);
            Check(dialog is not null, "it opens the print review");
            var view = (PrintReviewView)dialog!.Content!;
            Check(view.Summary!.EndsWith("1 note") && Tagged(view, "printCsv") is null, "the review is for one note, with no CSV");
            Check(All<CheckBox>(view).Count() == 0, "task content options are left out for a note");
            _ = view.PrintAsync(); Check(Until(() => pages.Count == 1), "Print opens the note's page");
            Check(pages[0].Contains("Launch plan") && pages[0].Contains("<strong>cache purge</strong>") && !pages[0].Contains("☐"), "the note prints as formatted text without a task checkbox");
            CloseDialogs(); Close(shown);
        }
        finally { PrintOutputs.OpenPage = null; CloseDialogs(); Close(main); }
    }

    static void ChangedSource()
    {
        var host = Filled(Fixtures.AddPlanning);
        var note = host.Find("tasks", Views.Detail.NoteFixtures.PinnedNotes(host))!;
        var captured = (JsonObject)note.DeepClone();
        var pages = new List<string>();
        PrintOutputs.OpenPage = html => { pages.Add(html); return TaskAlias.CompletedTask; };
        try
        {
            var view = new PrintReviewView(PrintReview.NoteDocument(captured), () => PrintReview.IsCurrent(host.Find("tasks", note.Id()), captured));
            var win = Show(view, 900, 700);
            _ = view.PrintAsync(); Check(Until(() => pages.Count == 1), "an unchanged note prints");
            Wait(TaskActions.Current.PatchAsync(host.Find("tasks", note.Id())!, new JsonObject { ["description"] = "Edited elsewhere" })); Pump(6);
            Check(Until(() => view.SourceChanged), "when the note changes behind the review, it says so");
            Check(All<TextBlock>(view).Any(t => (t.Text ?? "") == "Document changed"), "with the Mac's \"Document changed\" message");
            _ = view.PrintAsync(); Pump(4);
            Check(pages.Count == 1, "and no further output is produced");
            Close(win);
        }
        finally { PrintOutputs.OpenPage = null; }
    }
}
