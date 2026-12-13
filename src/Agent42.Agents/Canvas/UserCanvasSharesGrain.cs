using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// One shared canvas of a user. The RAW token is stored on purpose (the owner re-displays and copies the link, like
/// <see cref="UserShareLinksGrain"/>, gotchas: share link). A class with trailing <c>[Id(n)]</c> and defaults.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasShareLink")]
public sealed class CanvasShareLink
{
    [Id(0)]
    public string CanvasId { get; set; } = "";

    [Id(1)]
    public string Token { get; set; } = "";

    [Id(2)]
    public DateTimeOffset Created { get; set; }

    /// <summary>Default false (D7): html and image widgets stay out of the public view unless the owner ticked this.</summary>
    [Id(3)]
    public bool IncludeHtmlAndImages { get; set; }
}

[GenerateSerializer]
[Alias("Agent42.Agents.UserCanvasSharesState")]
public sealed class UserCanvasSharesState
{
    /// <summary>A <see cref="List{T}"/>, never an <c>IReadOnlyList</c>. Bounded by the per-user canvas cap.</summary>
    [Id(0)]
    public List<CanvasShareLink> Links { get; set; } = [];
}

/// <summary>
/// A user's canvas share links, keyed by user id (ADR 0166 MR-D). It keeps <see cref="ICanvasShareDirectoryGrain"/> in sync in
/// the ADR 0035 orders: enabling writes the list first and registers second (a crash leaves a dead link, and enabling again
/// re-registers it), while revoking, rotating and narrowing deregister or overwrite the DIRECTORY first (a crash leaves a dead
/// or a narrower link, never a live revoked one).
/// </summary>
[Alias("Agent42.Agents.IUserCanvasSharesGrain")]
public interface IUserCanvasSharesGrain : IGrainWithStringKey
{
    /// <summary>The canvas's link, or null when it is not shared.</summary>
    [Alias("GetAsync")]
    Task<CanvasShareLink?> GetAsync(string canvasId);

    /// <summary>Shares the canvas (minting a token) or, when it already is, sets the switch and re-registers the same token.</summary>
    [Alias("EnableAsync")]
    Task<CanvasShareLink> EnableAsync(string canvasId, bool includeHtmlAndImages);

    /// <summary>Replaces the token of a shared canvas (the old one dies first), or null when it is not shared.</summary>
    [Alias("RotateAsync")]
    Task<CanvasShareLink?> RotateAsync(string canvasId);

    /// <summary>Stops sharing: the directory entry goes first. A no-op when it was not shared.</summary>
    [Alias("RemoveAsync")]
    Task RemoveAsync(string canvasId);
}

/// <summary>See <see cref="IUserCanvasSharesGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-shares".</summary>
public sealed class UserCanvasSharesGrain(
    [PersistentState("canvas-shares", AgentGrain.StorageProviderName)] IPersistentState<UserCanvasSharesState> state)
    : Grain, IUserCanvasSharesGrain
{
    public Task<CanvasShareLink?> GetAsync(string canvasId) => Task.FromResult(Find(canvasId));

    public async Task<CanvasShareLink> EnableAsync(string canvasId, bool includeHtmlAndImages)
    {
        var userId = this.GetPrimaryKeyString();
        if (Find(canvasId) is { } existing)
        {
            // Directory first: turning the switch off must stop serving html at once, even if the state write then fails.
            await Directory(existing.Token).RegisterAsync(userId, canvasId, includeHtmlAndImages);
            existing.IncludeHtmlAndImages = includeHtmlAndImages;
            await state.WriteStateAsync();
            return existing;
        }

        var link = new CanvasShareLink
        {
            CanvasId = canvasId,
            Token = ShareToken.Generate().Raw,
            Created = DateTimeOffset.UtcNow,
            IncludeHtmlAndImages = includeHtmlAndImages,
        };
        state.State.Links.Add(link);
        await state.WriteStateAsync();
        await Directory(link.Token).RegisterAsync(userId, canvasId, includeHtmlAndImages);
        return link;
    }

    public async Task<CanvasShareLink?> RotateAsync(string canvasId)
    {
        if (Find(canvasId) is not { } link)
        {
            return null;
        }

        await Directory(link.Token).DeregisterAsync();
        link.Token = ShareToken.Generate().Raw;
        await state.WriteStateAsync();
        await Directory(link.Token).RegisterAsync(this.GetPrimaryKeyString(), canvasId, link.IncludeHtmlAndImages);
        return link;
    }

    public async Task RemoveAsync(string canvasId)
    {
        if (Find(canvasId) is not { } link)
        {
            return;
        }

        await Directory(link.Token).DeregisterAsync();
        state.State.Links.RemoveAll(l => l.CanvasId == canvasId);
        await state.WriteStateAsync();
    }

    private CanvasShareLink? Find(string canvasId) => state.State.Links.Find(l => l.CanvasId == canvasId);

    private ICanvasShareDirectoryGrain Directory(string token)
        => GrainFactory.GetGrain<ICanvasShareDirectoryGrain>(ShareToken.Hash(token));
}
