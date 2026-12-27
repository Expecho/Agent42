using System.Text.RegularExpressions;
using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class DotnetAppRunner
{
    public async Task<AppRunResult> TestAsync(
        string code, string tests, IReadOnlyDictionary<string, string> fakeSecrets, CancellationToken cancellationToken = default)
    {
        if (AppSourceValidation.Check(code) is { } refusal)
        {
            return new AppRunResult(AppRunStatus.Refused, -1, "", refusal);
        }

        if (!await _gate.WaitAsync(options.BusyWait, cancellationToken))
        {
            return Busy();
        }

        try
        {
            using var workspace = new AppWorkspace();
            await AppScaffold.WriteAsync(workspace.Root, code, tests, cancellationToken);
            return await BuildTestsAsync(workspace, cancellationToken)
                ?? await RunTestsAsync(workspace, fakeSecrets, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Null when the test project built.
    private async Task<AppRunResult?> BuildTestsAsync(AppWorkspace workspace, CancellationToken cancellationToken)
    {
        var convert = workspace.DotnetStartInfo("project", "convert", "app.cs", "--output", "converted");
        var converted = await AppProcess.RunAsync(convert, "", options.BuildTimeout, cancellationToken);
        if (converted.ExitCode != 0)
        {
            return Failed(AppRunStatus.BuildFailed, converted);
        }

        var build = BuildStartInfo(workspace, Path.Combine("tests", "tests.csproj"), Path.Combine(workspace.Root, "out"));
        var built = await AppProcess.RunAsync(build, "", options.BuildTimeout, cancellationToken);
        return built.ExitCode == 0
            ? null
            : Failed(built.TimedOut ? AppRunStatus.TimedOut : AppRunStatus.BuildFailed, built);
    }

    private async Task<AppRunResult> RunTestsAsync(
        AppWorkspace workspace, IReadOnlyDictionary<string, string> fakeSecrets, CancellationToken cancellationToken)
    {
        var start = workspace.DotnetStartInfo(Path.Combine(workspace.Root, "out", "tests.dll"));
        start.Environment["DOTNET_GCHeapHardLimit"] = $"0x{options.GcHeapLimitBytes:X}";
        foreach (var (name, value) in fakeSecrets)
        {
            start.Environment[name] = value;
        }

        var result = await AppProcess.RunAsync(start, "", options.RunTimeout, cancellationToken);
        if (result.TimedOut)
        {
            return Failed(AppRunStatus.TimedOut, result);
        }

        // The runner exits 0 when there is nothing to run.
        var ran = SomeTestRan().IsMatch(result.Output.Text);
        var exit = result.ExitCode == 0 && !ran ? 1 : result.ExitCode;
        return new AppRunResult(
            AppRunStatus.Completed, exit, Tail(result.Output.Text), ran ? Tail(result.Error.Text) : "No test ran.");
    }

    private static AppRunResult Failed(AppRunStatus status, AppProcessResult result) =>
        new(status, result.ExitCode, "", Tail(result.Output.Text + result.Error.Text));

    // The end holds the summary. Nothing to mask: a test run only ever sees fake secrets.
    private static string Tail(string text) =>
        text.Length <= AppLimits.MaxTestOutputChars ? text : text[^AppLimits.MaxTestOutputChars..];

    [GeneratedRegex(@"Total:\s*[1-9]")]
    private static partial Regex SomeTestRan();
}
