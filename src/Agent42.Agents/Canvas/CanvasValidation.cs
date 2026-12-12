namespace Agent42.Agents;

/// <summary>The outcome of validating widget content: valid, or refused with a message the model can act on.</summary>
public readonly record struct CanvasValidation(bool IsValid, string? Refusal)
{
    /// <summary>The content is acceptable.</summary>
    public static CanvasValidation Valid { get; } = new(true, null);

    /// <summary>The content is refused. Keep the message apostrophe-free (it is JSON-escaped on its way to the model).</summary>
    public static CanvasValidation Refuse(string message) => new(false, message);
}
