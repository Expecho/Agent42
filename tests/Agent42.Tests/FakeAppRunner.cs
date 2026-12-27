using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Records what would have run and answers with what the test set up, so no test builds code by accident.</summary>
public sealed class FakeAppRunner : IAppRunner
{
    public ConcurrentQueue<AppRunRequest> Requests { get; } = new();

    public Func<AppRunRequest, AppRunResult> Respond { get; set; } =
        request => new AppRunResult(AppRunStatus.Completed, 0, "ran:" + request.Input, "");

    public Task<AppRunResult> RunAsync(AppRunRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue(request);
        return Task.FromResult(Respond(request));
    }
}
