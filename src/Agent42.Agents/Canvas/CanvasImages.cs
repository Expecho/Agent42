namespace Agent42.Agents;

/// <summary>
/// The upload gate for an image widget (plan-canvas S9). The bytes are classified by their MAGIC NUMBERS, never by a name,
/// a mime hint or a file extension, and only the four raster formats a tile needs are accepted. SVG is refused on purpose:
/// it is an active format (script, external references), and an <c>&lt;img&gt;</c> of one would be a second place to get that
/// wrong. The served <c>Content-Type</c> is re-derived from the stored bytes, so it is always one of the four below.
/// </summary>
public static class CanvasImages
{
    /// <summary>Longest base64 text worth decoding: the cap's 4/3 expansion plus padding and a little line-break slack.</summary>
    public const int MaxBase64Chars = (CanvasLimits.MaxImageBytes / 3 + 1) * 4 + 1024;

    /// <summary>The key suffix that marks a content blob as raw uploaded image bytes (not the UTF-8 JSON of the other kinds).</summary>
    public const string BlobKeySuffix = ".img";

    /// <summary>Decodes base64 (a <c>data:image/...;base64,</c> prefix is tolerated) and checks size and magic bytes.</summary>
    public static CanvasImageUpload Decode(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return CanvasImageUpload.Refuse("imageBase64 is empty.");
        }

        var text = StripDataUriPrefix(base64.Trim());
        if (text.Length > MaxBase64Chars)
        {
            return CanvasImageUpload.Refuse(TooLarge);
        }

        var buffer = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, buffer, out var written))
        {
            return CanvasImageUpload.Refuse("imageBase64 is not valid base64.");
        }

        if (written > CanvasLimits.MaxImageBytes)
        {
            return CanvasImageUpload.Refuse(TooLarge);
        }

        var bytes = buffer.AsSpan(0, written).ToArray();
        return Sniff(bytes) is { } contentType
            ? CanvasImageUpload.Accept(bytes, contentType)
            : CanvasImageUpload.Refuse(
                "the image is not a PNG, JPEG, GIF or WebP (checked by its bytes, not its name). SVG is not accepted as an image.");
    }

    /// <summary>The content type of a PNG, JPEG, GIF or WebP by its magic bytes, or null for anything else.</summary>
    public static string? Sniff(ReadOnlySpan<byte> b)
    {
        if (b.StartsWith(PngSignature))
        {
            return "image/png";
        }

        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        return b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8, 4).SequenceEqual("WEBP"u8) ? "image/webp" : null;
    }

    // Not a "..."u8 literal: 0x89 is not valid UTF-8 on its own.
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static string TooLarge
        => $"the image is larger than {CanvasLimits.MaxImageBytes / 1024} KB. It was not stored (never resized or truncated).";

    private static string StripDataUriPrefix(string text)
    {
        if (!text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var comma = text.IndexOf(',');
        return comma > 0 && comma < 100 ? text[(comma + 1)..] : text;
    }
}

/// <summary>The result of <see cref="CanvasImages.Decode"/>: the bytes and sniffed type, or a refusal.</summary>
public sealed record CanvasImageUpload(byte[]? Bytes, string? ContentType, string? Refusal)
{
    public bool IsValid => Bytes is not null;

    public static CanvasImageUpload Accept(byte[] bytes, string contentType) => new(bytes, contentType, null);

    public static CanvasImageUpload Refuse(string refusal) => new(null, null, refusal);
}
