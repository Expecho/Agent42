namespace Agent42.Agents;

// The map kind (ADR 0167): the shape and every bound live in CanvasMapSpec.TryParse, which is also what the renderer parses, so what is
// accepted here is exactly what can be drawn. Over a bound is refused, never truncated.
public static partial class CanvasWidgetValidator
{
    private static CanvasValidation ValidateMap(string content) =>
        CanvasMapSpec.TryParse(content, out _, out var error) ? CanvasValidation.Valid : CanvasValidation.Refuse(error);
}
