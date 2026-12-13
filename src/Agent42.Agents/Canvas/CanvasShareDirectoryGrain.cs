using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// The canvas a share token resolves to (ADR 0166 MR-D): who owns it, which canvas, and whether the link also shows html and
/// image widgets (D7, off unless the owner ticked it). Crosses the grain boundary, so explicit member ids.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasShareTarget")]
public sealed record CanvasShareTarget(
    [property: Id(0)] string UserId,
    [property: Id(1)] string CanvasId,
    [property: Id(2)] bool IncludeHtmlAndImages);

[GenerateSerializer]
[Alias("Agent42.Agents.CanvasShareDirectoryState")]
public sealed class CanvasShareDirectoryState
{
    // Null until a hash is registered; ResolveAsync keys "registered" off UserId and CanvasId being present.
    [Id(0)]
    public string? UserId { get; set; }

    [Id(1)]
    public string? CanvasId { get; set; }

    /// <summary>Default false: a document that lost it (Cosmos omits defaults) reads as the SAFE value, never as "show html".</summary>
    [Id(2)]
    public bool IncludeHtmlAndImages { get; set; }
}

/// <summary>
/// Global canvas share-token-hash to canvas directory, grain key = the hash (<see cref="ShareToken.Hash"/>). Its OWN grain type,
/// never <see cref="IShareLinkDirectoryGrain"/> or the fleet one: a conversation or fleet token can never open a canvas and a
/// canvas token can never open either. <see cref="UserCanvasSharesGrain"/> keeps it in sync on every change.
/// </summary>
[Alias("Agent42.Agents.ICanvasShareDirectoryGrain")]
public interface ICanvasShareDirectoryGrain : IGrainWithStringKey
{
    /// <summary>Points this hash at the canvas with the given html/image switch (idempotent, overwrites).</summary>
    [Alias("RegisterAsync")]
    Task RegisterAsync(string userId, string canvasId, bool includeHtmlAndImages);

    /// <summary>The canvas this hash points at, or null (the public route then answers 404).</summary>
    [Alias("ResolveAsync")]
    Task<CanvasShareTarget?> ResolveAsync();

    /// <summary>Removes the registration, so the link stops resolving. This IS the revocation.</summary>
    [Alias("DeregisterAsync")]
    Task DeregisterAsync();
}

/// <summary>See <see cref="ICanvasShareDirectoryGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-share-directory".</summary>
public sealed class CanvasShareDirectoryGrain(
    [PersistentState("canvas-share-directory", AgentGrain.StorageProviderName)] IPersistentState<CanvasShareDirectoryState> state)
    : Grain, ICanvasShareDirectoryGrain
{
    public async Task RegisterAsync(string userId, string canvasId, bool includeHtmlAndImages)
    {
        state.State.UserId = userId;
        state.State.CanvasId = canvasId;
        state.State.IncludeHtmlAndImages = includeHtmlAndImages;
        await state.WriteStateAsync();
    }

    public Task<CanvasShareTarget?> ResolveAsync()
        => Task.FromResult(
            state.State is { UserId: { Length: > 0 } userId, CanvasId: { Length: > 0 } canvasId }
                ? new CanvasShareTarget(userId, canvasId, state.State.IncludeHtmlAndImages)
                : null);

    public async Task DeregisterAsync()
    {
        state.State.UserId = null;
        state.State.CanvasId = null;
        state.State.IncludeHtmlAndImages = false;
        await state.ClearStateAsync();
    }
}
