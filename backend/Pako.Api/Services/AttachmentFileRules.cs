namespace Pako.Api.Services;

public static class AttachmentFileRules
{
    private static readonly Dictionary<string, (string[] ContentTypes, Func<byte[], bool> Sniff)> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = (["application/pdf"], b => StartsWith(b, "%PDF-"u8)),
        [".png"] = (["image/png"], b => StartsWith(b, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])),
        [".jpg"] = (["image/jpeg", "image/jpg", "image/pjpeg"], b => StartsWith(b, [0xFF, 0xD8, 0xFF])),
        [".jpeg"] = (["image/jpeg", "image/jpg", "image/pjpeg"], b => StartsWith(b, [0xFF, 0xD8, 0xFF])),
        [".gif"] = (["image/gif"], b => StartsWith(b, "GIF8"u8)),
        [".webp"] = (["image/webp"], b => b.Length > 12 && StartsWith(b, "RIFF"u8) && b.AsSpan(8, 4).SequenceEqual("WEBP"u8)),
    };

    public static bool IsAllowed(string fileName, string? contentType, byte[] content)
    {
        var extension = Path.GetExtension(fileName ?? string.Empty);
        if (!Allowed.TryGetValue(extension, out var rule)) return false;
        if (!string.IsNullOrWhiteSpace(contentType)
            && !rule.ContentTypes.Contains(contentType.Split(';')[0].Trim(), StringComparer.OrdinalIgnoreCase)
            && !string.Equals(contentType.Split(';')[0].Trim(), "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return rule.Sniff(content);
    }

    private static bool StartsWith(byte[] content, ReadOnlySpan<byte> prefix) => content.AsSpan().StartsWith(prefix);
}
