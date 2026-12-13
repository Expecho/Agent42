using System.Text.Json;

namespace Agent42.Agents;

// The checklist kind: a list of items with a state each and an optional progress (ADR 0166 amendment). Pure data; unknown properties are
// ignored, anything else is refused, never truncated.
public static partial class CanvasWidgetValidator
{
    private const string ChecklistShape =
        "checklist content must be {\"title\":\"Release 1.4\",\"items\":[{\"text\":\"Run tests\",\"state\":\"done\",\"note\":\"5361 passed\"}],\"progress\":0.4} " +
        "(items required: 1 to 50 entries with text and state todo, doing, done or failed).";

    private static readonly HashSet<string> ChecklistStates = new(StringComparer.Ordinal) { "todo", "doing", "done", "failed" };

    private static CanvasValidation ValidateChecklist(string content)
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
                return CanvasValidation.Refuse(ChecklistShape);
            }

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return CanvasValidation.Refuse(ChecklistShape);
            }

            var count = items.GetArrayLength();
            if (count < 1 || count > CanvasLimits.MaxChecklistItems)
            {
                return CanvasValidation.Refuse($"checklist needs 1 to {CanvasLimits.MaxChecklistItems} items, got {count}. Nothing was stored (never truncated).");
            }

            var index = 0;
            foreach (var item in items.EnumerateArray())
            {
                var bad = ChecklistItem(item, index++);
                if (!bad.IsValid)
                {
                    return bad;
                }
            }

            return FirstRefusal(ChecklistTitle(root), ChecklistProgress(root));
        }
    }

    private static CanvasValidation ChecklistItem(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return CanvasValidation.Refuse($"checklist item {index + 1} must be an object with text and state.");
        }

        var text = StringProp(item, "text");
        if (string.IsNullOrWhiteSpace(text) || text.Length > CanvasLimits.MaxChecklistTextChars)
        {
            return CanvasValidation.Refuse($"checklist item {index + 1}: text is required, at most {CanvasLimits.MaxChecklistTextChars} characters.");
        }

        if (StringProp(item, "state") is not { } state || !ChecklistStates.Contains(state))
        {
            return CanvasValidation.Refuse($"checklist item {index + 1}: state must be todo, doing, done or failed.");
        }

        return OptionalChecklistString(item, "note", CanvasLimits.MaxChecklistNoteChars, $"checklist item {index + 1}");
    }

    private static CanvasValidation ChecklistTitle(JsonElement root)
        => OptionalChecklistString(root, "title", CanvasLimits.MaxChecklistTitleChars, "checklist");

    private static CanvasValidation OptionalChecklistString(JsonElement obj, string name, int max, string owner)
    {
        if (!obj.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        return p.ValueKind == JsonValueKind.String && p.GetString()!.Length <= max
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse($"{owner}: {name} must be a string of at most {max} characters.");
    }

    private static CanvasValidation ChecklistProgress(JsonElement root)
    {
        if (!root.TryGetProperty("progress", out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        return p.ValueKind == JsonValueKind.Number && IsFiniteMetricNumber(p) && p.GetDouble() is >= 0 and <= 1
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse("checklist progress must be a number from 0 to 1 (it is refused, not clamped).");
    }
}
