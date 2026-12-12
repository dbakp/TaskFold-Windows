using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Data;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>A small invented picture (sky, sun and hills) as PNG bytes, so previews and self tests have an image to paste without touching the disk or network.</summary>
public static class FixtureImage
{
    static uint[]? _table;

    static uint Crc(byte[] data, int start, int length)
    {
        _table ??= Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
        var crc = 0xFFFFFFFFu;
        for (var i = start; i < start + length; i++) crc = _table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    static void Chunk(Stream output, string type, byte[] body)
    {
        var bytes = new byte[4 + body.Length];
        for (var i = 0; i < 4; i++) bytes[i] = (byte)type[i];
        body.CopyTo(bytes, 4);
        void Be(uint v) { output.WriteByte((byte)(v >> 24)); output.WriteByte((byte)(v >> 16)); output.WriteByte((byte)(v >> 8)); output.WriteByte((byte)v); }
        Be((uint)body.Length); output.Write(bytes); Be(Crc(bytes, 0, bytes.Length));
    }

    /// <summary>A PNG of the given size.</summary>
    public static byte[] Png(int width = 640, int height = 400)
    {
        var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (var x = 0; x < width; x++)
            {
                double t = (double)y / height;
                var (r, g, b) = ((byte)(255 - 120 * t), (byte)(170 - 20 * t), (byte)(120 + 100 * t));
                var dx = x - width * .7; var dy = y - height * .38;
                if (dx * dx + dy * dy < height * height * .035) (r, g, b) = (255, 236, 170);
                var hill = height * (.72 + .08 * Math.Sin(x / (double)width * 6.0));
                if (y > hill) (r, g, b) = ((byte)(40 + 30 * Math.Sin(x / 60.0)), (byte)(110 + 20 * (y - hill) / height), 90);
                raw.WriteByte(r); raw.WriteByte(g); raw.WriteByte(b);
            }
        }
        var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true)) z.Write(raw.ToArray());
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        header[0] = (byte)(width >> 24); header[1] = (byte)(width >> 16); header[2] = (byte)(width >> 8); header[3] = (byte)width;
        header[4] = (byte)(height >> 24); header[5] = (byte)(height >> 16); header[6] = (byte)(height >> 8); header[7] = (byte)height;
        header[8] = 8; header[9] = 2;
        Chunk(png, "IHDR", header); Chunk(png, "IDAT", compressed.ToArray()); Chunk(png, "IEND", []);
        return png.ToArray();
    }
}

/// <summary>Preview screens for image comments and the print review: comment-images, image-preview, print-review (list), print-review-note, print-review-changed.</summary>
public static class CommentImagePreviews
{
    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        return new Window { Width = width, Height = height, Content = border };
    }

    /// <summary>The comment attachment object for an invented picture.</summary>
    public static JsonObject Attachment(string name = "Pasted image 3f9a1c2e.png", int width = 640, int height = 400)
        => CommentImages.Attachment(FixtureImage.Png(width, height), name, "image/png");

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("comment-images", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var id = DetailFixtures.RichTask(host);
            var task = host.Find("tasks", id)!;
            var comments = new JsonArray();
            foreach (var c in task["comments"]!.AsArray()) comments.Add(c!.DeepClone());
            comments.Add(CommentImages.Comment("Here is the staging page after the redirect fix.", host.UserId, "You", Attachment("staging-page.png", 640, 400)));
            comments.Add(CommentImages.Comment("", host.UserId, "You", Attachment()));
            TaskActions.Current.PatchAsync(task, new JsonObject { ["comments"] = comments }).GetAwaiter().GetResult();
            return DetailFixtures.Preview(id, null, true, 1900);
        });
        yield return ("image-preview", () => Frame(new ImagePreviewView(Attachment("staging-page.png", 1280, 800)), 860, 640));
        yield return ("image-preview-zoomed", () =>
        {
            var view = new ImagePreviewView(Attachment("staging-page.png", 1280, 800));
            view.ZoomIn(); view.ZoomIn();
            return Frame(view, 860, 640);
        });
        yield return ("print-review", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            FeatureRegistry.Register();
            return Frame(new PrintReviewView(PrintExport.Capture()), 900, 760);
        });
        yield return ("print-review-note", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var note = host.Find("tasks", NoteFixtures.PinnedNotes(host))!;
            return Frame(new PrintReviewView(PrintReview.NoteDocument(note)), 900, 760);
        });
        yield return ("print-review-letter", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            FeatureRegistry.Register();
            var view = new PrintReviewView(PrintExport.Capture());
            view.SetPaper(PrintPaper.Letter); view.SetNotes(false);
            return Frame(view, 900, 760);
        });
        yield return ("print-review-changed", () =>
        {
            var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var note = host.Find("tasks", NoteFixtures.PinnedNotes(host))!;
            var view = new PrintReviewView(PrintReview.NoteDocument(note), () => false);
            _ = view.PrintAsync();
            return Frame(view, 900, 480);
        });
    }
}
