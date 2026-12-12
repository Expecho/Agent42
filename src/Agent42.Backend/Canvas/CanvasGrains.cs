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
}

/// <summary><see cref="ICanvasGrains"/> over the grain factory: canvases by <see cref="CanvasKeys.GrainKey"/>, index and registry by user id.</summary>
public sealed class CanvasGrains(IGrainFactory grains) : ICanvasGrains
{
    public ICanvasGrain Canvas(string userId, string canvasId) => grains.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(userId, canvasId));

    public ICanvasIndexGrain Index(string userId) => grains.GetGrain<ICanvasIndexGrain>(userId);

    public ICanvasAgentRegistryGrain Agents(string userId) => grains.GetGrain<ICanvasAgentRegistryGrain>(userId);
}
