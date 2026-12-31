using System.Collections.Concurrent;
using System.Reflection;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Keeps what a producer logged (ADR 0185).</summary>
public sealed class RecordingLogbook : ILogbookWriter
{
    private readonly ConcurrentQueue<(string UserId, LogbookWork Work)> _writes = new();

    public IReadOnlyList<(string UserId, LogbookWork Work)> Writes => [.. _writes];

    public Task<string?> WriteAsync(string userId, LogbookWork work)
    {
        _writes.Enqueue((userId, work));
        return Task.FromResult<string?>("202612-" + new string('0', 32));
    }
}

/// <summary>A grain factory whose every grain answers a call with <see cref="Answer"/>.</summary>
public class BrokenGrainFactory : DispatchProxy
{
    public Func<Task<DateTimeOffset?>> Answer { get; set; } = null!;

    public static IGrainFactory Create(Func<Task<DateTimeOffset?>> answer)
    {
        var factory = Create<IGrainFactory, BrokenGrainFactory>();
        ((BrokenGrainFactory)factory).Answer = answer;
        return factory;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var index = Create<ILogbookGrain, BrokenIndex>();
        ((BrokenIndex)index).Answer = Answer;
        return index;
    }

    public class BrokenIndex : DispatchProxy
    {
        public Func<Task<DateTimeOffset?>> Answer { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer();
    }
}
