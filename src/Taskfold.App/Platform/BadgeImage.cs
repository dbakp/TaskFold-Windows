using System;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Taskfold.App.Platform;

/// <summary>Draws the small count badge for the taskbar button: a crimson disc with white digits, as a PNG. Runs headless, so a preview can show it.</summary>
public static class BadgeImage
{
    /// <summary>Pixels of the square icon (Windows draws an overlay at 16 device-independent pixels; 32 stays crisp at 200%).</summary>
    public const int Size = 32;

    /// <summary>The badge for <paramref name="text"/> ("7", "42", "99+") as a bitmap.</summary>
    public static RenderTargetBitmap Render(string text, int size = Size)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext();
        var crimson = new SolidColorBrush(Color.FromRgb(0xC8, 0x10, 0x2E));
        context.DrawEllipse(crimson, new Pen(Brushes.White, size / 16.0), new Point(size / 2.0, size / 2.0), size / 2.0 - size / 32.0, size / 2.0 - size / 32.0);
        var fontSize = size * (text.Length <= 1 ? 0.62 : text.Length == 2 ? 0.52 : 0.40);
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), fontSize, Brushes.White);
        context.DrawText(formatted, new Point((size - formatted.Width) / 2, (size - formatted.Height) / 2));
        return bitmap;
    }

    /// <summary>The badge as PNG bytes.</summary>
    public static byte[] Png(string text, int size = Size)
    {
        using var bitmap = Render(text, size);
        using var stream = new MemoryStream();
        bitmap.Save(stream);
        return stream.ToArray();
    }
}
