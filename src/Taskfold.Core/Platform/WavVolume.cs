using System.Buffers.Binary;

namespace Taskfold.Core;

/// <summary>Scales the samples of a PCM WAV file in memory (winmm PlaySound has no volume control).</summary>
public static class WavVolume
{
    /// <summary>
    /// Returns a copy of <paramref name="wav"/> with every sample multiplied by <paramref name="gain"/> (0..1 typical).
    /// Supports 8, 16, 24 and 32-bit integer PCM and 32-bit float (also inside WAVE_FORMAT_EXTENSIBLE).
    /// Unsupported or malformed input is returned unchanged (as a copy).
    /// </summary>
    public static byte[] Scale(byte[] wav, double gain)
    {
        var result = wav.ToArray();
        if (result.Length < 12 || !Tag(result, 0, "RIFF") || !Tag(result, 8, "WAVE")) return result;

        int format = 0, bits = 0;
        var pos = 12;
        while (pos + 8 <= result.Length)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(pos + 4));
            var body = pos + 8;
            if (Tag(result, pos, "fmt ") && size >= 16 && body + 16 <= result.Length)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(body));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(body + 14));
                if (format == 0xFFFE && size >= 26 && body + 26 <= result.Length)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(body + 24)); // sub-format GUID starts with the format tag
            }
            else if (Tag(result, pos, "data"))
            {
                var length = (int)Math.Min(size, (uint)(result.Length - body)); // tolerate a bogus size such as 0xFFFFFFFF
                ScaleData(result.AsSpan(body, length), format, bits, gain);
                return result;
            }
            var next = (long)body + size + (size & 1);
            if (next > result.Length) break;
            pos = (int)next;
        }
        return result;
    }

    private static void ScaleData(Span<byte> data, int format, int bits, double gain)
    {
        switch (format, bits)
        {
            case (1, 8):
                for (var i = 0; i < data.Length; i++) data[i] = (byte)Math.Clamp(Math.Round((data[i] - 128) * gain) + 128, 0, 255);
                break;
            case (1, 16):
                for (var i = 0; i + 1 < data.Length; i += 2)
                    BinaryPrimitives.WriteInt16LittleEndian(data[i..], (short)Math.Clamp(Math.Round(BinaryPrimitives.ReadInt16LittleEndian(data[i..]) * gain), short.MinValue, short.MaxValue));
                break;
            case (1, 24):
                for (var i = 0; i + 2 < data.Length; i += 3)
                {
                    var v = data[i] | (data[i + 1] << 8) | ((sbyte)data[i + 2] << 16);
                    var s = (int)Math.Clamp(Math.Round(v * gain), -8388608, 8388607);
                    data[i] = (byte)s; data[i + 1] = (byte)(s >> 8); data[i + 2] = (byte)(s >> 16);
                }
                break;
            case (1, 32):
                for (var i = 0; i + 3 < data.Length; i += 4)
                    BinaryPrimitives.WriteInt32LittleEndian(data[i..], (int)Math.Clamp(Math.Round(BinaryPrimitives.ReadInt32LittleEndian(data[i..]) * gain), int.MinValue, int.MaxValue));
                break;
            case (3, 32):
                for (var i = 0; i + 3 < data.Length; i += 4)
                    BinaryPrimitives.WriteSingleLittleEndian(data[i..], (float)(BinaryPrimitives.ReadSingleLittleEndian(data[i..]) * gain));
                break;
        }
    }

    private static bool Tag(byte[] b, int offset, string tag) =>
        offset + 4 <= b.Length && b[offset] == tag[0] && b[offset + 1] == tag[1] && b[offset + 2] == tag[2] && b[offset + 3] == tag[3];
}
