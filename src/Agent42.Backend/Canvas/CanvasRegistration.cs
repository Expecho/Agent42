using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agent42.Backend;

/// <summary>
/// Registers the canvas's host-varying ports (ADR 0105). The blob port is registered per host: production takes the Azure
/// adapter with <c>TryAdd</c>, so the file adapter that <c>AddFileStores</c> registered first (self-host) wins, and DevHost
/// registers <see cref="InMemoryCanvasBlobs"/> itself. Call it after <c>AddStorageProvider</c>.
/// </summary>
public static class CanvasRegistration
{
    /// <summary>Production and self-host: the <c>canvas</c> Blob container, unless a host registered its own port first.</summary>
    public static void AddCanvasBlobs(this IServiceCollection services)
        => services.TryAddSingleton<ICanvasBlobs, AzureCanvasBlobs>();

    /// <summary>
    /// The one canvas writer and what it shares: the live-event hub (singleton, in-process by design, rule 12), the per-author
    /// write limiter and the grain seam. Identical in every host, but it needs <see cref="ICanvasBlobs"/> (<see cref="AddCanvasBlobs"/>
    /// or a host's own port) and an <see cref="IGrainFactory"/>.
    /// </summary>
    public static void AddCanvasService(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ICanvasGrains, CanvasGrains>();
        services.TryAddSingleton<CanvasEventHub>();
        services.TryAddSingleton<CanvasWriteLimiter>();
        services.TryAddSingleton<CanvasUserWriteBudget>();
        services.TryAddSingleton<CanvasAppendBudget>();
        services.TryAddSingleton<CanvasQuestionWaiters>();
        services.TryAddSingleton<CanvasShareLimiter>();
        services.TryAddSingleton(new CanvasShareLiveSettings());
        services.TryAddSingleton<CanvasShareLiveGate>();
        services.TryAddSingleton<OfficePresenceLimiter>();
        services.TryAddSingleton<CanvasService>();

        // The chat tools' port (plan canvas-chat-push): the grain resolves it optionally, so a host without it says "unavailable".
        services.TryAddSingleton<ICanvasWriter, CanvasWriterAdapter>();

        // The idle-retention sweep's port (ADR 0166 amendment): the index grain resolves it optionally and only asks it to start.
        services.TryAddSingleton<ICanvasSweeper, CanvasSweeper>();
    }
}
