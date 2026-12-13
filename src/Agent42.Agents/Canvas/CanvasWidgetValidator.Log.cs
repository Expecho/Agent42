using System.Text;

namespace Agent42.Agents;

// The log kind: plain text, one entry per line (ADR 0166 amendment). Over a cap is refused on create and replace, never truncated;
// only an append rolls the oldest lines off (the service does that, see CanvasService.Append).
public static partial class CanvasWidgetValidator
{
    private static CanvasValidation ValidateLog(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return CanvasValidation.Refuse("log content is empty.");
        }

        if (Encoding.UTF8.GetByteCount(content) > CanvasLimits.MaxLogBytes)
        {
            return CanvasValidation.Refuse($"log content is larger than {CanvasLimits.MaxLogBytes / 1024} KB. It was not stored (never truncated).");
        }

        var lines = CanvasLogText.Lines(content);
        if (lines.Length > CanvasLimits.MaxLogLines)
        {
            return CanvasValidation.Refuse($"log has {lines.Length} lines, at most {CanvasLimits.MaxLogLines}. It was not stored (never truncated).");
        }

        var tooLong = Array.FindIndex(lines, l => l.TrimEnd('\r').Length > CanvasLimits.MaxLogLineChars);
        return tooLong < 0
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse($"log line {tooLong + 1} is longer than {CanvasLimits.MaxLogLineChars} characters. It was not stored (never truncated).");
    }
}
