using System.Text.Json;

namespace Agent42.Agents;

// The metric kind: one headline number (ADR 0166 amendment). Pure data; unknown properties are ignored, anything else is refused.
public static partial class CanvasWidgetValidator
{
    private const string MetricShape =
        "metric content must be {\"label\":\"Tests failing\",\"value\":3,\"unit\":\"tests\",\"delta\":-2,\"good\":\"down\",\"trend\":[9,7,5,3]} (label and value required).";

    private static CanvasValidation ValidateMetric(string content)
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
                return CanvasValidation.Refuse(MetricShape);
            }

            var label = StringProp(root, "label");
            if (string.IsNullOrWhiteSpace(label) || label.Length > CanvasLimits.MaxMetricLabelChars)
            {
                return CanvasValidation.Refuse($"metric label is required, at most {CanvasLimits.MaxMetricLabelChars} characters.");
            }

            return FirstRefusal(
                MetricNumberOrString(root, "value", required: true),
                MetricNumberOrString(root, "delta", required: false),
                MetricUnit(root),
                MetricGood(root),
                MetricTrend(root));
        }
    }

    private static CanvasValidation FirstRefusal(params CanvasValidation[] results)
    {
        foreach (var result in results)
        {
            if (!result.IsValid)
            {
                return result;
            }
        }

        return CanvasValidation.Valid;
    }

    private static CanvasValidation MetricNumberOrString(JsonElement root, string name, bool required)
    {
        if (!root.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return required ? CanvasValidation.Refuse($"metric {name} is required: a number or a string.") : CanvasValidation.Valid;
        }

        return p.ValueKind switch
        {
            JsonValueKind.Number => IsFiniteMetricNumber(p)
                ? CanvasValidation.Valid
                : CanvasValidation.Refuse($"metric {name} must be a finite number of at most {CanvasLimits.MaxMetricNumberChars} characters."),
            JsonValueKind.String => p.GetString()!.Length <= CanvasLimits.MaxMetricValueChars
                ? CanvasValidation.Valid
                : CanvasValidation.Refuse($"metric {name} as a string is at most {CanvasLimits.MaxMetricValueChars} characters."),
            _ => CanvasValidation.Refuse($"metric {name} must be a number or a string."),
        };
    }

    private static bool IsFiniteMetricNumber(JsonElement e)
        => e.GetRawText().Length <= CanvasLimits.MaxMetricNumberChars && e.TryGetDouble(out var d) && double.IsFinite(d);

    private static CanvasValidation MetricUnit(JsonElement root)
    {
        if (!root.TryGetProperty("unit", out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        return p.ValueKind == JsonValueKind.String && p.GetString()!.Length <= CanvasLimits.MaxMetricUnitChars
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse($"metric unit must be a string of at most {CanvasLimits.MaxMetricUnitChars} characters.");
    }

    private static CanvasValidation MetricGood(JsonElement root)
    {
        if (!root.TryGetProperty("good", out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        return p.ValueKind == JsonValueKind.String && p.GetString() is "up" or "down"
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse("metric good must be \"up\" or \"down\" (the direction that is good).");
    }

    private static CanvasValidation MetricTrend(JsonElement root)
    {
        if (!root.TryGetProperty("trend", out var p) || p.ValueKind == JsonValueKind.Null)
        {
            return CanvasValidation.Valid;
        }

        if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() > CanvasLimits.MaxMetricTrendPoints)
        {
            return CanvasValidation.Refuse($"metric trend must be an array of at most {CanvasLimits.MaxMetricTrendPoints} numbers. Nothing was stored (never truncated).");
        }

        return p.EnumerateArray().All(e => e.ValueKind == JsonValueKind.Number && IsFiniteMetricNumber(e))
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse("metric trend entries must be finite numbers.");
    }
}
