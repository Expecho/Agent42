using System.Text.Json;

namespace Agent42.Agents;

// The code kind: a source snippet or a unified diff (ADR 0166 amendment). Content is JSON {"language","code","filename"}. The language is a
// SHAPE check (ArtifactLimits.IsValidLanguage), not an allowlist, but mermaid and chart are refused: the rich renderer would turn them into
// a diagram or a Chart.js chart from agent text, past those kinds' own limits. Over a cap is refused, never truncated.
public static partial class CanvasWidgetValidator
{
    private const string CodeShape =
        "code content must be {\"language\":\"csharp\",\"code\":\"...\",\"filename\":\"Program.cs\"} " +
        "(language and code required; language \"diff\" for a unified diff, \"text\" for no highlighting; filename optional).";

    private static CanvasValidation ValidateCode(string content)
    {
        if (!TryParseJson(content, out var doc, out var refusal))
        {
            return refusal;
        }

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return CanvasValidation.Refuse(CodeShape);
            }

            return FirstRefusal(CodeLanguage(root), CodeBody(root), CodeFilename(root));
        }
    }

    private static CanvasValidation CodeLanguage(JsonElement root)
    {
        var language = StringProp(root, "language");
        if (!ArtifactLimits.IsValidLanguage(language))
        {
            return CanvasValidation.Refuse("code language is required: lowercase letters, digits, + # - (at most 20 characters), e.g. csharp, diff or text.");
        }

        return language is "mermaid" or "chart"
            ? CanvasValidation.Refuse($"code language \"{language}\" is not allowed: use the diagram or chart widget kind instead.")
            : CanvasValidation.Valid;
    }

    private static CanvasValidation CodeBody(JsonElement root)
    {
        if (StringProp(root, "code") is not { } code || code.Length == 0)
        {
            return CanvasValidation.Refuse(CodeShape);
        }

        var lines = CanvasLogText.Lines(CanvasLogText.Normalize(code));
        return lines.Length > CanvasLimits.MaxCodeLines
            ? CanvasValidation.Refuse($"code has {lines.Length} lines, at most {CanvasLimits.MaxCodeLines}. It was not stored (never truncated).")
            : CanvasValidation.Valid;
    }

    private static CanvasValidation CodeFilename(JsonElement root)
    {
        if (!root.TryGetProperty("filename", out var filename) || filename.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        return filename.ValueKind == JsonValueKind.String && filename.GetString()!.Length <= CanvasLimits.MaxCodeFilenameChars
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse($"code filename must be a string of at most {CanvasLimits.MaxCodeFilenameChars} characters.");
    }
}
