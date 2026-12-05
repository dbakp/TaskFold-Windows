using System;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Taskfold.App.Preview;

/// <summary>Draws the Taskfold mark (crimson tile, white check, peach fold) and writes Taskfold.ico and PNGs.</summary>
public static class IconMaker
{
    public static void Write(string directory)
    {
        Directory.CreateDirectory(directory);
        int[] sizes = [16, 24, 32, 48, 64, 128, 256];
        var pngs = new byte[sizes.Length][];
        for (var i = 0; i < sizes.Length; i++)
        {
            using var bitmap = Render(sizes[i]);
            using var ms = new MemoryStream();
            bitmap.Save(ms);
            pngs[i] = ms.ToArray();
        }
        File.WriteAllBytes(Path.Combine(directory, "taskfold-256.png"), pngs[^1]);

        using var ico = new BinaryWriter(File.Create(Path.Combine(directory, "Taskfold.ico")));
        ico.Write((ushort)0); ico.Write((ushort)1); ico.Write((ushort)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var i = 0; i < sizes.Length; i++)
        {
            ico.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); ico.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
            ico.Write((byte)0); ico.Write((byte)0); ico.Write((ushort)1); ico.Write((ushort)32);
            ico.Write((uint)pngs[i].Length); ico.Write((uint)offset);
            offset += pngs[i].Length;
        }
        foreach (var png in pngs) ico.Write(png);
    }

    public static RenderTargetBitmap Render(int size)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext();
        var s = size / 1024.0;
        using (context.PushTransform(Matrix.CreateScale(s, s)))
        {
            var tile = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromRgb(0xFF, 0x52, 0x42), 0), new GradientStop(Color.FromRgb(0xCF, 0x12, 0x42), 1) },
            };
            context.DrawRectangle(tile, null, new RoundedRect(new Rect(64, 64, 896, 896), 200));
            // The same paths as the Mac icon layers (Check.svg and Fold.svg), scaled into the tile.
            using (context.PushTransform(Matrix.CreateScale(0.78, 0.78) * Matrix.CreateTranslation(112, 112)))
            {
                context.DrawGeometry(Brushes.White, null, Geometry.Parse("M170 502 L255 417 L428 590 L769 249 L854 334 L428 760 Z"));
                context.DrawGeometry(new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0xA3)), null, Geometry.Parse("M769 249 L854 334 L799 486 L728 405 Z"));
            }
        }
        return bitmap;
    }
}
