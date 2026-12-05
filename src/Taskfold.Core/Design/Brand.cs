using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>An sRGB colour with components in 0...1. Port of the shared <c>BrandRGB</c>.</summary>
public readonly record struct BrandRgb(double Red, double Green, double Blue)
{
    public BrandRgb(uint hex) : this(((hex >> 16) & 0xFF) / 255.0, ((hex >> 8) & 0xFF) / 255.0, (hex & 0xFF) / 255.0) { }

    /// <summary>"#C8102E" or "C8102E"; null for anything else.</summary>
    public static BrandRgb? FromHex(string text)
    {
        var digits = text.StartsWith('#') ? text[1..] : text;
        return digits.Length == 6 && uint.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? new BrandRgb(v) : null;
    }

    public string Hex => string.Create(CultureInfo.InvariantCulture, $"#{Byte(Red):X2}{Byte(Green):X2}{Byte(Blue):X2}");
    public static int Byte(double c) => (int)Math.Round(c * 255, MidpointRounding.AwayFromZero);

    static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    /// <summary>WCAG 2 relative luminance.</summary>
    public double Luminance => 0.2126 * Linear(Red) + 0.7152 * Linear(Green) + 0.0722 * Linear(Blue);

    /// <summary>WCAG 2 contrast ratio, 1...21.</summary>
    public double Contrast(BrandRgb other)
    {
        double a = Luminance, b = other.Luminance;
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>This colour at <paramref name="opacity"/> over an opaque background.</summary>
    public BrandRgb Over(BrandRgb background, double opacity)
    {
        var o = Math.Clamp(opacity, 0, 1);
        return new BrandRgb(Red * o + background.Red * (1 - o), Green * o + background.Green * (1 - o), Blue * o + background.Blue * (1 - o));
    }

    public (double L, double A, double B) Oklab
    {
        get
        {
            double r = Linear(Red), g = Linear(Green), b = Linear(Blue);
            var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
            var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
            var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
            return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
                    1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
                    0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
        }
    }

    /// <summary>OKLCh: lightness, chroma and hue angle in degrees.</summary>
    public (double L, double C, double H) Oklch
    {
        get
        {
            var p = Oklab;
            var h = Math.Atan2(p.B, p.A) * 180 / Math.PI;
            if (h < 0) h += 360;
            return (p.L, Math.Sqrt(p.A * p.A + p.B * p.B), h);
        }
    }
}

/// <summary>One role's light and dark value.</summary>
public readonly record struct BrandPair(BrandRgb Light, BrandRgb Dark)
{
    public BrandPair(uint light, uint dark) : this(new BrandRgb(light), new BrandRgb(dark)) { }
    public BrandRgb Value(bool dark) => dark ? Dark : Light;
}

/// <summary>Taskfold's colour system, identical to the Mac and iOS values.</summary>
public static class Brand
{
    public static readonly BrandPair Crimson = new(0xC8102E, 0xFF4F6B);
    public static readonly BrandPair CrimsonOnTint = new(0x9E0C24, 0xFF7A8F);
    public static readonly BrandPair Ink = new(0x1C1A1B, 0xF3EFF0);
    public static readonly BrandPair Secondary = new(0x6E6A6C, 0xA39C9F);
    public static readonly BrandPair Ground = new(0xFBFAF9, 0x141113);
    public static readonly BrandPair Surface = new(0xFFFFFF, 0x2C2629);
    public static readonly BrandPair Cell = new(0xFFFFFF, 0x1F1B1C);
    public static readonly BrandPair OnCrimson = new(0xFFFFFF, 0x141113);
    public static readonly BrandPair CrimsonFill = new(0xC8102E, 0xE0284A);

    public static class Ring
    {
        public const double Size = 72, DoneWidth = 10, OpenWidth = 6, Gap = 2, RemainderWidth = 1;
    }

    /// <summary>White or ink, whichever reads better on <paramref name="fill"/>.</summary>
    public static BrandRgb TextOn(BrandRgb fill)
    {
        BrandRgb white = new(0xFFFFFF), ink = Ink.Light;
        return fill.Contrast(white) >= fill.Contrast(ink) ? white : ink;
    }

    /// <summary>The eight accents of Settings ▸ Appearance; "rose" (Crimson) is the default.</summary>
    public static readonly IReadOnlyList<(string Id, string Name, BrandRgb Colour)> Accents =
    [
        ("rose", "Crimson", new BrandRgb(0.784, 0.063, 0.180)), ("coral", "Coral", new BrandRgb(0.96, 0.36, 0.30)),
        ("amber", "Amber", new BrandRgb(0.95, 0.60, 0.10)), ("moss", "Moss", new BrandRgb(0.24, 0.62, 0.40)),
        ("teal", "Teal", new BrandRgb(0.10, 0.60, 0.62)), ("sky", "Sky", new BrandRgb(0.16, 0.50, 0.92)),
        ("indigo", "Indigo", new BrandRgb(0.36, 0.36, 0.86)), ("plum", "Plum", new BrandRgb(0.62, 0.30, 0.72)),
    ];

    /// <summary>Resolves a stored accent ("rose", …, or "custom:RRGGBB").</summary>
    public static BrandRgb AccentValue(string? stored)
    {
        if (stored is not null && stored.StartsWith("custom:", StringComparison.Ordinal) && BrandRgb.FromHex(stored[7..]) is { } custom) return custom;
        foreach (var a in Accents) if (a.Id == stored) return a.Colour;
        return Accents[0].Colour;
    }

    /// <summary>The accent moved toward white (dark) or black (light) until it reaches 4.5:1 on the reference grey.</summary>
    public static BrandRgb AdaptiveAccent(string? stored, bool dark)
    {
        var b = AccentValue(stored);
        var bg = dark ? 0.20 : 0.92;
        var background = new BrandRgb(bg, bg, bg);
        var rgb = b;
        for (var step = 0; step <= 100; step++)
        {
            var amount = step / 100.0;
            rgb = dark ? new BrandRgb(b.Red + (1 - b.Red) * amount, b.Green + (1 - b.Green) * amount, b.Blue + (1 - b.Blue) * amount)
                       : new BrandRgb(b.Red * (1 - amount), b.Green * (1 - amount), b.Blue * (1 - amount));
            if (rgb.Contrast(background) >= 4.5) break;
        }
        return rgb;
    }
}

/// <summary>Priority is the strength of the check ring, not a hue.</summary>
public readonly record struct CheckStrength(double LineWidth, bool IsCrimson, double StrokeLight, double StrokeDark, double FillLight, double FillDark)
{
    public static CheckStrength ForPriority(int priority) => priority switch
    {
        1 => new(2.5, true, 1, 1, 0.15, 0.18),
        2 => new(2, true, 0.6, 0.6, 0, 0),
        3 => new(1.5, false, 0.4, 0.45, 0, 0),
        _ => new(1, false, 0.25, 0.28, 0, 0),
    };
}

/// <summary>One project identity hue.</summary>
public sealed record ProjectHue(string Id, string Name, BrandPair Pair);

/// <summary>Maps stored project colours to the eight identity hues, exactly as the other clients do.</summary>
public static class ProjectPalette
{
    public static readonly IReadOnlyList<ProjectHue> Hues =
    [
        new("work", "Blue", new BrandPair(0x2F5BD3, 0x6F93FF)), new("home", "Teal", new BrandPair(0x0B7B73, 0x3FC2B6)),
        new("personal", "Amber", new BrandPair(0xC77B12, 0xF0A43A)), new("focus", "Violet", new BrandPair(0x7A3E9D, 0xB07BD6)),
        new("garden", "Moss", new BrandPair(0x4F7A2A, 0x8BBE5A)), new("studio", "Indigo", new BrandPair(0x4338A8, 0xB3A8F7)),
        new("travel", "Sky", new BrandPair(0x1A6FA3, 0x5DB6EC)), new("admin", "Slate", new BrandPair(0x4A5568, 0xA0AEC0)),
    ];

    public static readonly ProjectHue Inbox = new("inbox", "Ink", new BrandPair(0x6E6A6C, 0xA39C9F));

    public static readonly IReadOnlyDictionary<string, uint> NamedColours = new Dictionary<string, uint>
    {
        ["berry_red"] = 0xB8255F, ["red"] = 0xDB4035, ["orange"] = 0xFF9933, ["yellow"] = 0xFAD000, ["olive_green"] = 0xAFB83B,
        ["lime_green"] = 0x7ECC49, ["green"] = 0x299438, ["mint_green"] = 0x6ACCBC, ["teal"] = 0x158FAD, ["sky_blue"] = 0x14AAF5,
        ["light_blue"] = 0x96C3EB, ["blue"] = 0x4073FF, ["grape"] = 0x884DFF, ["violet"] = 0xAF38EB, ["lavender"] = 0xEB96EB,
        ["magenta"] = 0xE05194, ["salmon"] = 0xFF8D85, ["charcoal"] = 0x808080, ["grey"] = 0xB8B8B8, ["gray"] = 0x8E8E93, ["taupe"] = 0xCCAC93,
        ["purple"] = 0xAF52DE, ["pink"] = 0xFF2D55,
    };

    public static ProjectHue Hue(string? stored, string projectId)
    {
        if (Rgb(stored) is { } rgb) return Nearest(rgb);
        return projectId.Length == 0 ? Inbox : Hues[StableIndex(projectId)];
    }

    public static BrandRgb? Rgb(string? stored)
    {
        var raw = stored?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw)) return null;
        return NamedColours.TryGetValue(raw, out var named) ? new BrandRgb(named) : BrandRgb.FromHex(raw);
    }

    public static ProjectHue Nearest(BrandRgb rgb)
    {
        var target = rgb.Oklch;
        if (target.C < 0.04) return Hues[7];
        ProjectHue best = Hues[0];
        var bestScore = double.MaxValue;
        for (var i = 0; i < Hues.Count - 1; i++)
        {
            var p = Hues[i].Pair.Light.Oklch;
            var dh = Math.Abs(target.H - p.H);
            var score = Math.Min(dh, 360 - dh) / 180 + Math.Abs(target.L - p.L) * 0.5;
            if (score < bestScore) { bestScore = score; best = Hues[i]; }
        }
        return best;
    }

    /// <summary>FNV-1a over the id's UTF-8 bytes: the same id picks the same hue on every device.</summary>
    public static int StableIndex(string id)
    {
        var hash = 0xcbf29ce484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(id)) { hash ^= b; unchecked { hash *= 0x100000001b3UL; } }
        return (int)(hash % (ulong)Hues.Count);
    }
}
