using System.Collections.Concurrent;
using Agent42.Agents;
using Orleans.Runtime;

namespace Agent42.Tests;

/// <summary>
/// The owner's end of the replica mailbox (ADR 0176) as a recording stand-in, one per test silo: it records which silo served a call, so a test
/// can prove a call reached the OWNER, and answers with what the test set.
/// </summary>
public sealed class FakeReplicaWorkEndpoint(ILocalSiloDetails silo) : IReplicaWorkEndpoint
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => [.. _calls];

    public ReplicaCallOutcome Outcome { get; set; } = ReplicaCallOutcome.Ok;

    public IReadOnlyList<string> Lines { get; set; } = [];

    /// <summary>When set, the stream stays open after its lines, until cancelled (an idle follower).</summary>
    public bool HoldOpen { get; set; }

    /// <summary>Set when a held stream was cancelled.</summary>
    public bool StreamCancelled { get; private set; }

    public void Reset()
    {
        _calls.Clear();
        Outcome = ReplicaCallOutcome.Ok;
        Lines = [];
        HoldOpen = false;
        StreamCancelled = false;
    }

    public Task<ReplicaCallOutcome> StopFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"{silo.Name}:stop:{userId}:{taskId}");
        return Task.FromResult(Outcome);
    }

    public Task<ReplicaCallOutcome> AnswerFleetTaskHereAsync(string userId, string taskId, string answer, int? questionId, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"{silo.Name}:answer:{userId}:{taskId}:{answer}:{questionId}");
        return Task.FromResult(Outcome);
    }

    public Task<IAsyncEnumerable<string>?> SubscribeFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken)
    {
        _calls.Enqueue($"{silo.Name}:subscribe:{userId}:{taskId}");
        return Task.FromResult<IAsyncEnumerable<string>?>(Stream(cancellationToken));
    }

    private async IAsyncEnumerable<string> Stream([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var line in Lines)
        {
            yield return line;
        }

        if (HoldOpen)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                StreamCancelled = true;
                throw;
            }
        }
    }
}