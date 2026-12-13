namespace Agent42.Agents;

// The question kind (ADR 0168): the shape and every bound live in CanvasQuestionSpec.TryParse, which is also what the owner's answer is
// checked against and what the page draws, so what is accepted here is exactly what can be answered. Over a bound is refused, never truncated.
public static partial class CanvasWidgetValidator
{
    private static CanvasValidation ValidateQuestion(string content) =>
        CanvasQuestionSpec.TryParse(content, out _, out var error) ? CanvasValidation.Valid : CanvasValidation.Refuse(error);
}
