namespace Agent42.Agents;

/// <summary>One run of a user app: its source, the input for stdin and the values of the secrets it declared.</summary>
public sealed record AppRunRequest(string Code, string Input, IReadOnlyDictionary<string, string> Secrets);

public enum AppRunStatus
{
    /// <summary>The app ran to completion; see the exit code.</summary>
    Completed,

    /// <summary>The source was refused before any build.</summary>
    Refused,

    BuildFailed,
    TimedOut,

    /// <summary>Another build or run held the one slot for too long.</summary>
    Busy,
}

/// <summary>The outcome. <see cref="Output"/> and <see cref="Error"/> are already masked and truncated.</summary>
public sealed record AppRunResult(AppRunStatus Status, int ExitCode, string Output, string Error)
{
    public bool Succeeded => Status == AppRunStatus.Completed && ExitCode == 0;
}

/// <summary>Builds and runs a user app inside this process's container (ADR 0182). Not a sandbox.</summary>
public interface IAppRunner
{
    Task<AppRunResult> RunAsync(AppRunRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="tests"/> (xunit.v3) against the app, in a project the HOST generates. Succeeds only when at
    /// least one test ran and none failed. <paramref name="fakeSecrets"/> are never real values.
    /// </summary>
    Task<AppRunResult> TestAsync(
        string code, string tests, IReadOnlyDictionary<string, string> fakeSecrets, CancellationToken cancellationToken = default);
}
