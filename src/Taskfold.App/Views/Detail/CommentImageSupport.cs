using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>An image taken from the clipboard or a dropped file, ready to attach to a comment.</summary>
public sealed record CommentImageData(byte[] Data, string Name, string Type);

/// <summary>Reading images from the clipboard and drops, drawing a comment's thumbnail, and the preview and open actions (the Mac's CommentEditor and CommentAttachmentPreview).</summary>
public static class CommentImageSupport
{
    /// <summary>Opens a file in its default app. Replaced by self tests so nothing launches.</summary>
    public static Func<string, byte[], Task>? Opener;
    /// <summary>Shows the preview window. Replaced by self tests so no window opens.</summary>
    public static Func<JsonObject, Task>? Previewer;

    static readonly Dictionary<string, Bitmap?> Cache = [];

    /// <summary>The decoded image of an attachment, or null when it is not an image that can be read.</summary>
    public static Bitmap? Decode(JsonObject attachment)
    {
        var key = attachment.StrOr("id") + "|" + attachment.StrOr("url").Length;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        Bitmap? bitmap = null;
        if (CommentImages.IsImage(attachment) && CommentImages.TryRead(attachment, out var data, out _))
        {
            try { bitmap = new Bitmap(new MemoryStream(data)); } catch (Exception) { bitmap = null; }
        }
        if (Cache.Count > 64) Cache.Clear();
        return Cache[key] = bitmap;
    }

    /// <summary>PNG bytes of a bitmap, or null when it cannot be encoded.</summary>
    public static byte[]? Png(Bitmap bitmap)
    {
        try { using var stream = new MemoryStream(); bitmap.Save(stream); return stream.ToArray(); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// The image on the clipboard: a bitmap (stored as PNG, named "Pasted image ..."), or the first image file that was copied in a folder.
    /// Null when the clipboard holds no image. Throws <see cref="FeatureFailure"/> for an image that is too large or unreadable.
    /// </summary>
    public static async Task<CommentImageData?> ReadClipboardAsync(IClipboard clipboard)
    {
        Bitmap? bitmap = null;
        try { bitmap = await clipboard.TryGetBitmapAsync(); } catch (Exception) { }
        if (bitmap is not null)
        {
            using (bitmap)
            {
                if (Png(bitmap) is not { } png) throw new FeatureFailure("This clipboard image could not be read.");
                return new CommentImageData(png, CommentImages.PastedName(), "image/png");
            }
        }
        IStorageItem[]? items = null;
        try { items = await clipboard.TryGetFilesAsync(); } catch (Exception) { }
        return await FirstImageFileAsync(items);
    }

    /// <summary>The first image file among dropped or copied files, or null.</summary>
    public static async Task<CommentImageData?> FirstImageFileAsync(IEnumerable<IStorageItem>? items)
    {
        foreach (var file in (items ?? []).OfType<IStorageFile>())
        {
            if (CommentImages.TypeForFileName(file.Name) is not { } type) continue;
            if (file.TryGetLocalPath() is { } path && new FileInfo(path).Length > CommentImages.MaximumBytes) throw new FeatureFailure("Choose an image smaller than 5 MB.");
            await using var stream = await file.OpenReadAsync();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            return new CommentImageData(buffer.ToArray(), file.Name, type);
        }
        return null;
    }

    /// <summary>A comment's attachment: the thumbnail (click to preview) under a paperclip and the file name; any other attachment is just a link-like row.</summary>
    public static Control Thumbnail(JsonObject attachment)
    {
        var name = attachment.StrOr("name", "Attachment");
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        if (Decode(attachment) is { } bitmap)
        {
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 160, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
            stack.Children.Add(new Border { Child = image, CornerRadius = new CornerRadius(6), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left });
        }
        var label = K.Wrap(4, new SymbolIcon { Symbol = Symbol.Attach, FontSize = 12, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center }, K.Text(name, "meta", "TextSecondary", wrap: false));
        stack.Children.Add(label);
        var button = new Button { Content = stack, Tag = "commentImage", Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(button, "Open attachment");
        Avalonia.Automation.AutomationProperties.SetName(button, "Open attachment " + name);
        button.Click += (_, _) => _ = OpenAsync(attachment);
        return button;
    }

    /// <summary>Opens an image in the preview window; other attachments open in their default app.</summary>
    public static async Task OpenAsync(JsonObject attachment)
    {
        try
        {
            if (Previewer is { } fake) { await fake(attachment); return; }
            if (Decode(attachment) is not null) { await Shell.ShowDialogAsync(new ImagePreviewView(attachment), attachment.StrOr("name", "Image"), 860, 640); return; }
            if (CommentImages.TryRead(attachment, out var data, out _)) { await OpenInDefaultAppAsync(attachment.StrOr("name"), data); return; }
            Shell.Toast?.Invoke("This attachment cannot be opened.");
        }
        catch (Exception e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>Writes the bytes into their own temporary folder under the attachment's name and opens that file in its default app.</summary>
    public static async Task OpenInDefaultAppAsync(string name, byte[] data)
    {
        if (Opener is { } fake) { await fake(name, data); return; }
        var dir = Path.Combine(Path.GetTempPath(), "taskfold-attachment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, CommentImages.SafeFileName(name));
        try
        {
            await File.WriteAllBytesAsync(path, data);
            if (Shell.Window is { } window && await window.StorageProvider.TryGetFileFromPathAsync(path) is { } file) await window.Launcher.LaunchFileAsync(file);
            else throw new InvalidOperationException("No window to open the file from.");
        }
        catch (Exception)
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
            throw new FeatureFailure("This attachment cannot be opened.");
        }
    }
}

/// <summary>
/// A larger look at an image attached to a comment (the Windows counterpart of Quick Look): the picture fitted to the window, zoom in and out,
/// actual size, and "Open in default app". Escape closes it.
/// </summary>
public sealed class ImagePreviewView : UserControl
{
    const double Step = 1.25, Smallest = .1, Largest = 8;
    readonly JsonObject _attachment;
    readonly Bitmap? _bitmap;
    readonly Image _image = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    readonly TextBlock _zoomLabel = K.Text("", "meta", "TextSecondary", wrap: false);
    double? _scale; // null = fit to the window

    public ImagePreviewView(JsonObject attachment)
    {
        _attachment = attachment;
        _bitmap = CommentImageSupport.Decode(attachment);
        _image.Source = _bitmap;
        var name = attachment.StrOr("name", "Image");
        var size = attachment.Long("size") is { } bytes ? " · " + Format(bytes) : "";
        var dims = _bitmap is null ? "" : $" · {_bitmap.PixelSize.Width} × {_bitmap.PixelSize.Height}";

        var title = K.Stack(0, K.Text(name, null, weight: FontWeight.SemiBold, wrap: false), K.Text((attachment.StrOr("type") is { Length: > 0 } t ? t : "Image") + dims + size, "meta", "TextSecondary", wrap: false));
        var fit = K.Btn("Fit", () => { _scale = null; Apply(); });
        var actual = K.Btn("Actual size", () => { _scale = 1; Apply(); });
        var zoomOut = K.IconBtn(Symbol.ZoomOut, "Zoom out", () => Zoom(1 / Step));
        var zoomIn = K.IconBtn(Symbol.ZoomIn, "Zoom in", () => Zoom(Step));
        var open = K.Btn("Open in default app", () => _ = OpenAsync(), "primary small");
        var close = K.Btn("Close", () => Shell.CloseDialog(this));
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 12) };
        bar.Children.Add(title);
        var tools = K.Wrap(4, zoomOut, _zoomLabel, zoomIn, fit, actual, open, close);
        tools.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tools, 1);
        bar.Children.Add(tools);

        _scroll.Content = _image;
        _scroll.SizeChanged += (_, _) => { if (_scale is null) Apply(); };
        var stage = new Border { Child = _scroll, Background = K.Brush("Surface"), BorderBrush = K.Brush("Separator"), BorderThickness = new Thickness(0, 1, 0, 0) };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(stage);
        Content = root;
        if (_bitmap is null) stage.Child = new TextBlock { Text = "This image could not be shown.", Margin = new Thickness(20), Foreground = K.Brush("TextSecondary") };
        Apply();
    }

    /// <summary>The zoom shown, as a percentage of the picture's own size ("Fit" has the scale it works out to).</summary>
    public double Percent => Math.Round(CurrentScale() * 100);

    /// <summary>True while the picture is fitted to the window.</summary>
    public bool IsFit => _scale is null;

    double CurrentScale()
    {
        if (_bitmap is null) return 1;
        if (_scale is { } s) return s;
        var w = _scroll.Bounds.Width <= 0 ? 800 : _scroll.Bounds.Width - 2;
        var h = _scroll.Bounds.Height <= 0 ? 520 : _scroll.Bounds.Height - 2;
        return Math.Min(1, Math.Min(w / _bitmap.Size.Width, h / _bitmap.Size.Height)) is var fit && fit > 0 ? fit : 1;
    }

    void Zoom(double factor)
    {
        _scale = Math.Clamp(CurrentScale() * factor, Smallest, Largest);
        Apply();
    }

    void Apply()
    {
        if (_bitmap is null) return;
        var scale = CurrentScale();
        _image.Stretch = Stretch.Fill;
        _image.Width = _bitmap.Size.Width * scale;
        _image.Height = _bitmap.Size.Height * scale;
        _zoomLabel.Text = (_scale is null ? "Fit · " : "") + Math.Round(scale * 100) + "%";
    }

    async System.Threading.Tasks.Task OpenAsync()
    {
        try
        {
            if (CommentImages.TryRead(_attachment, out var data, out _)) await CommentImageSupport.OpenInDefaultAppAsync(_attachment.StrOr("name", "Image"), data);
        }
        catch (Exception e) { Shell.Toast?.Invoke(e.Message); }
    }

    static string Format(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1048576 ? (bytes / 1024.0).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " KB" : (bytes / 1048576.0).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + " MB";

    /// <summary>Zoom in by a step (for tests).</summary>
    public void ZoomIn() => Zoom(Step);
    /// <summary>Back to fit (for tests).</summary>
    public void FitToWindow() { _scale = null; Apply(); }
    /// <summary>Actual size (for tests).</summary>
    public void ActualSize() { _scale = 1; Apply(); }
}
