using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Agent42.Agents;

/// <summary>
/// Removes secret values from what an app printed, THEN truncates. Catches accidents only: an app can encode a value
/// any way it likes.
/// </summary>
public static class AppOutput
{
    private const string Mask = "***";
    private const string Truncated = "\n[truncated]";

    /// <param name="captureCut">The raw text was cut while it was captured, so its tail may hold half a secret.</param>
    public static string Clean(string raw, IEnumerable<string> secrets, int maxChars, bool captureCut = false)
    {
        var needles = secrets.Where(s => s.Length > 0).SelectMany(Forms).Distinct(StringComparer.Ordinal)
            .OrderByDescending(n => n.Length)
            .ToList();
        var text = needles.Aggregate(raw, (current, needle) => current.Replace(needle, Mask, StringComparison.Ordinal));
        if (captureCut && needles.Count > 0)
        {
            text = text[..Math.Max(0, text.Length - needles[0].Length + 1)];
        }

        return text.Length <= maxChars && !captureCut ? text : text[..Math.Min(text.Length, maxChars)] + Truncated;
    }

    // Raw, base64 (with and without padding), URL-encoded and both JSON escapings.
    private static IEnumerable<string> Forms(string secret)
    {
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        return
        [
            secret,
            base64,
            base64.TrimEnd('='),
            Uri.EscapeDataString(secret),
            JsonEncodedText.Encode(secret).ToString(),
            JsonEncodedText.Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        ];
    }
}
