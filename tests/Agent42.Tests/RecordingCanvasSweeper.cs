using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// An <see cref="ICanvasSweeper"/> that records which users a reminder tick asked to sweep, instead of deleting anything. Registered as a
/// concrete singleton in <see cref="TestSiloConfigurator"/> and reset per test, like <see cref="FakeCanvasWriter"/>.
/// </summary>
public sealed class RecordingCanvasSweeper : ICanvasSweeper
{
    private readonly ConcurrentQueue<string> _started = new();

    /// <summary>The user ids a tick asked to sweep, in order.</summary>
    public IReadOnlyList<string> Started => [.. _started];

    public void StartSweep(string userId) => _started.Enqueue(userId);

    public void Reset() => _started.Clear();
}
