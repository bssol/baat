namespace Baat.Infrastructure;

public static class VoiceNoteMedia
{
    // Match the declared recorder format to its container before enabling inline playback.
    public static string? Detect(ReadOnlySpan<byte> header, string? declaredType)
    {
        var type = declaredType?.Split(';')[0].Trim().ToLowerInvariant();
        return type switch
        {
            "audio/webm" when header.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) => type,
            "audio/ogg" when header.StartsWith("OggS"u8) => type,
            "audio/mp4" when header.Length >= 12 && header.Slice(4, 4).SequenceEqual("ftyp"u8) => type,
            _ => null
        };
    }
}
