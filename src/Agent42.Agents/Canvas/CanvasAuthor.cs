namespace Agent42.Agents;

/// <summary>Who wrote a widget. Persisted by NAME on the widget record, so keep the values append-only.</summary>
public enum CanvasAuthorKind
{
    /// <summary>An external canvas agent, authenticated by its API key.</summary>
    Agent,

    /// <summary>The canvas owner, from the canvas page.</summary>
    Owner,

    /// <summary>An Agent 42 chat on the owner's behalf (the follow-up chat-push plan).</summary>
    Chat,
}

/// <summary>
/// The author of one canvas write. Every write takes one of these, never a key type, so a chat author needs no
/// schema change later. The widget record stores the three fields flat (<c>AuthorId</c>, <c>AuthorName</c>,
/// <c>AuthorKind</c>); this is the in-flight value. <see cref="Actor"/> is a display-only sub-identity under a key (ADR 0166 amendment):
/// never part of an access, ownership or rate-limit decision, which all use <see cref="Id"/>.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasAuthor")]
public readonly record struct CanvasAuthor(
    [property: Id(0)] string Id,
    [property: Id(1)] string Name,
    [property: Id(2)] CanvasAuthorKind Kind,
    [property: Id(3)] string? Actor = null);
