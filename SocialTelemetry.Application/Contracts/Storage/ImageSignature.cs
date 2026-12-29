namespace SocialTelemetry.Application.Contracts.Storage;

internal static class ImageSignature
{
    public static bool Matches(ReadOnlySpan<byte> bytes, string? mimeType) => mimeType switch
    {
        "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
        _ => false
    };
}
