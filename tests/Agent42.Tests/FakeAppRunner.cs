using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Records what would have run and answers with what the test set up, so no test builds code by accident.</summary>
public sealed class FakeAppRunner : IAppRunner
{
    public ConcurrentQueue<AppRunRequest> Requests { get; } = new();

    public Func<AppRunRequest, AppRunResult> Respond { get; set; } =
        request => new AppRunResult(AppRunStatus.Completed, 0, "ran:" + request.Input, "");

    public Func<string, string, AppRunResult> RespondToTests { get; set; } =
        (_, _) => new AppRunResult(AppRunStatus.Completed, 0, "Total: 1", "");

    public ConcurrentQueue<IReadOnlyDictionary<string, string>> TestSecrets { get; } = new();

    public Task<AppRunResult> TestAsync(
        string code, string tests, IReadOnlyDictionary<string, string> fakeSecrets, CancellationToken cancellationToken = default)
    {
        TestSecrets.Enqueue(fakeSecrets);
        return Task.FromResult(RespondToTests(code, tests));
    }

    public Task<AppRunResult> RunAsync(AppRunRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue(request);
        return Task.FromResult(Respond(request));
    }
}
