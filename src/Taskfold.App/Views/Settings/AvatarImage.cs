using System;
using System.IO;
using SkiaSharp;

namespace Taskfold.App.Views.Settings;

/// <summary>Prepares a profile photo the way the Mac does: a centred square scaled to 512 pixels, saved as a JPEG.</summary>
public static class AvatarImage
{
    /// <summary>Decodes any common image format; throws <see cref="InvalidOperationException"/> when it cannot be read.</summary>
    public static byte[] Prepare(Stream source)
    {
        using var original = SKBitmap.Decode(source) ?? throw new InvalidOperationException("Could not read this photo.");
        var side = Math.Min(original.Width, original.Height);
        using var square = new SKBitmap(512, 512);
        using (var canvas = new SKCanvas(square))
        {
            canvas.Clear(SKColors.White);
            var crop = new SKRect((original.Width - side) / 2f, (original.Height - side) / 2f, (original.Width + side) / 2f, (original.Height + side) / 2f);
            using var image = SKImage.FromBitmap(original);
            canvas.DrawImage(image, crop, new SKRect(0, 0, 512, 512), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        using var picture = SKImage.FromBitmap(square);
        using var data = picture.Encode(SKEncodedImageFormat.Jpeg, 85) ?? throw new InvalidOperationException("Could not prepare this photo.");
        return data.ToArray();
    }
}
