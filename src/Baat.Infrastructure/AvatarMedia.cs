using System.Buffers.Binary;

namespace Baat.Infrastructure;

public static class AvatarMedia
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public static string? Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24 || data.Length > MaxBytes) return null;
        if (data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            data.Slice(12, 4).SequenceEqual("IHDR"u8) && data.Length >= 45 &&
            data.Slice(data.Length - 8, 4).SequenceEqual("IEND"u8))
            return Valid(BinaryPrimitives.ReadUInt32BigEndian(data[16..]), BinaryPrimitives.ReadUInt32BigEndian(data[20..])) ? "image/png" : null;
        if (data[0] != 255 || data[1] != 216 || data[^2] != 255 || data[^1] != 217) return null;
        var at = 2;
        while (at + 4 <= data.Length)
        {
            if (data[at++] != 255) return null;
            while (at < data.Length && data[at] == 255) at++;
            if (at >= data.Length) return null;
            var marker = data[at++];
            if (marker is 0xd9 or 0xda) return null;
            if (marker is 0x01 or >= 0xd0 and <= 0xd7) continue;
            if (at + 2 > data.Length) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[at..]);
            if (length < 2 || at + length > data.Length) return null;
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < 8) return null;
                return Valid(BinaryPrimitives.ReadUInt16BigEndian(data[(at + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(at + 3)..])) ? "image/jpeg" : null;
            }
            at += length;
        }
        return null;
    }
    static bool Valid(uint width, uint height) => width is > 0 and <= 2048 && height is > 0 and <= 2048;
}
