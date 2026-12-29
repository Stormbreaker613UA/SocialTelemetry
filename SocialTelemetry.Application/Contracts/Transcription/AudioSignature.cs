namespace SocialTelemetry.Application.Contracts.Transcription;

public static class AudioSignature
{
    // Container recognition only. Decoding still validates the audio stream.
    public static bool Matches(ReadOnlySpan<byte> header, string? mimeType = null)
    {
        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8))
            return mimeType is null or "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave";
        if (header.StartsWith("ID3"u8) || header.Length >= 2 && header[0] == 255 && (header[1] & 224) == 224)
            return mimeType is null or "audio/mpeg" or "audio/mp3" or "audio/aac" or "audio/x-aac";
        if (header.Length >= 8 && header[4..8].SequenceEqual("ftyp"u8))
            return mimeType is null or "audio/mp4" or "audio/x-m4a" or "audio/m4a";
        if (header.StartsWith("OggS"u8))
            return mimeType is null or "audio/ogg" or "audio/opus" or "application/ogg";
        return header.StartsWith(new byte[] { 26, 69, 223, 163 }) &&
            mimeType is null or "audio/webm" or "audio/x-matroska";
    }
}
