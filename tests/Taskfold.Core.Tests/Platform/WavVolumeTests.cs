using System.Buffers.Binary;
using System.Text;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class WavVolumeTests
{
    private static byte[] Wav(ushort format, ushort bits, byte[] data, bool extensible = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(0); w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(extensible ? 40 : 16);
        w.Write(extensible ? (ushort)0xFFFE : format); w.Write((ushort)1); w.Write(44100); w.Write(44100 * bits / 8); w.Write((ushort)(bits / 8)); w.Write(bits);
        if (extensible) { w.Write((ushort)22); w.Write(bits); w.Write(4); w.Write(format); w.Write(new byte[14]); }
        w.Write(Encoding.ASCII.GetBytes("LIST")); w.Write(3); w.Write(new byte[] { 1, 2, 3 }); w.Write((byte)0); // odd-sized chunk + pad
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data);
        return ms.ToArray();
    }

    private static byte[] Data(byte[] wav) => wav[^8..];

    [Fact]
    public void Pcm16_IsHalved()
    {
        var data = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(data, 10000);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(2), -10000);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(4), short.MaxValue);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(6), short.MinValue);
        var src = Wav(1, 16, data);
        var scaled = WavVolume.Scale(src, 0.5);
        Assert.Equal(src.Length, scaled.Length);
        var d = Data(scaled);
        Assert.Equal(5000, BinaryPrimitives.ReadInt16LittleEndian(d));
        Assert.Equal(-5000, BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(2)));
        Assert.Equal(16384, BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(4)));
        Assert.Equal(-16384, BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(6)));
        Assert.Equal(10000, BinaryPrimitives.ReadInt16LittleEndian(Data(src))); // input untouched
    }

    [Fact]
    public void Header_IsUntouched()
    {
        var src = Wav(1, 16, new byte[] { 1, 1, 1, 1 });
        Assert.Equal(src[..^4], WavVolume.Scale(src, 0.5)[..^4]);
    }

    [Fact]
    public void Pcm8_ScalesAroundMidpoint()
    {
        var scaled = WavVolume.Scale(Wav(1, 8, new byte[] { 128, 255, 0, 192 }), 0.5);
        Assert.Equal(new byte[] { 128, 192, 64, 160 }, scaled[^4..]);
    }

    [Fact]
    public void Pcm24_And_Float32_AndExtensible()
    {
        var d24 = new byte[] { 0x00, 0x00, 0x40 }; // 0x400000
        Assert.Equal(new byte[] { 0x00, 0x00, 0x20 }, WavVolume.Scale(Wav(1, 24, d24), 0.5)[^3..]);

        var f = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(f, 0.8f);
        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(WavVolume.Scale(Wav(3, 32, f), 0.5)[^4..]), 5);

        var ext = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(ext, 1000);
        Assert.Equal(500, BinaryPrimitives.ReadInt16LittleEndian(WavVolume.Scale(Wav(1, 16, ext, extensible: true), 0.5)[^2..]));
    }

    [Fact]
    public void Garbage_IsReturnedUnchanged()
    {
        var junk = new byte[] { 1, 2, 3, 4, 5 };
        Assert.Equal(junk, WavVolume.Scale(junk, 0.5));
        Assert.NotSame(junk, WavVolume.Scale(junk, 0.5));
        Assert.Empty(WavVolume.Scale(Array.Empty<byte>(), 0.5));
    }

    [Fact]
    public void BundledAssets_AreScalable()
    {
        var dir = FindSounds();
        if (dir is null) return;
        foreach (var file in Directory.GetFiles(dir, "*.wav"))
        {
            var src = File.ReadAllBytes(file);
            var scaled = WavVolume.Scale(src, 0.5);
            Assert.Equal(src.Length, scaled.Length);
            Assert.NotEqual(src, scaled);
        }
    }

    private static string? FindSounds()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "src", "Taskfold.App", "Assets", "Sounds");
            if (Directory.Exists(p)) return p;
        }
        return null;
    }
}
