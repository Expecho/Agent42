using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// How the canvas service reaches its grains. A seam so a test can make a grain fail; production is <see cref="CanvasGrains"/>
/// over the grain factory.
/// </summary>
public interface ICanvasGrains
{
    ICanvasGrain Canvas(string userId, string canvasId);

    ICanvasIndexGrain Index(string userId);

    ICanvasAgentRegistryGrain Agents(string userId);

    /// <summary>The user's canvas share links (ADR 0166 MR-D).</summary>
    IUserCanvasSharesGrain Shares(string userId);

    /// <summary>The public directory entry of a share token, by the token's hash.</summary>
    ICanvasShareDirectoryGrain ShareDirectory(string tokenHash);
}

/// <summary><see cref="ICanvasGrains"/> over the grain factory: canvases by <see cref="CanvasKeys.GrainKey"/>, index and registry by user id.</summary>
public sealed class CanvasGrains(IGrainFactory grains) : ICanvasGrains
{
    public ICanvasGrain Canvas(string userId, string canvasId) => grains.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(userId, canvasId));

    public ICanvasIndexGrain Index(string userId) => grains.GetGrain<ICanvasIndexGrain>(userId);

    public ICanvasAgentRegistryGrain Agents(string userId) => grains.GetGrain<ICanvasAgentRegistryGrain>(userId);

    public IUserCanvasSharesGrain Shares(string userId) => grains.GetGrain<IUserCanvasSharesGrain>(userId);

    public ICanvasShareDirectoryGrain ShareDirectory(string tokenHash) => grains.GetGrain<ICanvasShareDirectoryGrain>(tokenHash);
}
