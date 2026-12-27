using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

public sealed record AppRunnerOptions
{
    public TimeSpan BuildTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan BusyWait { get; init; } = TimeSpan.FromSeconds(30);
    public long GcHeapLimitBytes { get; init; } = 200 * 1024 * 1024;
    public long CacheBytes { get; init; } = 50 * 1024 * 1024;
}

/// <summary>
/// Builds a file-based app with the SDK and runs the built dll (ADR 0182): one build or run at a time per replica, a
/// cleared environment, secrets delivered through <c>Agent42.AppHook</c> on stdin, output masked and then truncated.
/// It runs in this container as this user: it limits accidents, it is not a sandbox.
/// </summary>
public sealed partial class DotnetAppRunner(AppRunnerOptions options) : IAppRunner, IDisposable
{
    private static readonly string HookPath = Path.Combine(AppContext.BaseDirectory, "Agent42.AppHook.dll");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AppBuildCache _cache = new(options.CacheBytes);

    public async Task<AppRunResult> RunAsync(AppRunRequest request, CancellationToken cancellationToken = default)
    {
        if (AppSourceValidation.Check(request.Code) is { } refusal)
        {
            return new AppRunResult(AppRunStatus.Refused, -1, "", refusal);
        }

        if (!await _gate.WaitAsync(options.BusyWait, cancellationToken))
        {
            return Busy();
        }

        try
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Code)));
            if (_cache.Get(key) is not { } app)
            {
                var (built, failure) = await BuildAsync(request, cancellationToken);
                if (built is null)
                {
                    return failure!;
                }

                _cache.Add(key, app = built);
            }

            return await ExecuteAsync(app, request, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(CompiledApp? App, AppRunResult? Failure)> BuildAsync(
        AppRunRequest request, CancellationToken cancellationToken)
    {
        using var workspace = new AppWorkspace();
        await AppScaffold.IsolateAsync(workspace.Root, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(workspace.Root, "app.cs"), request.Code, cancellationToken);
        var output = Path.Combine(workspace.Root, "out");
        var start = BuildStartInfo(workspace, "app.cs", output);
        start.ArgumentList.Add("-p:UseAppHost=false"); // only the dll is run; a test project needs its host

        var result = await AppProcess.RunAsync(start, "", options.BuildTimeout, cancellationToken);
        if (result.TimedOut)
        {
            return (null, new AppRunResult(AppRunStatus.TimedOut, -1, "", "The build took too long."));
        }

        if (result.ExitCode != 0)
        {
            var errors = AppOutput.Clean(
                result.Output.Text + result.Error.Text, request.Secrets.Values, AppLimits.MaxStderrChars);
            return (null, new AppRunResult(AppRunStatus.BuildFailed, result.ExitCode, "", errors));
        }

        var files = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(output, file), File.ReadAllBytes);
        return (new CompiledApp(files), null);
    }

    private async Task<AppRunResult> ExecuteAsync(
        CompiledApp app, AppRunRequest request, CancellationToken cancellationToken)
    {
        using var workspace = new AppWorkspace();
        foreach (var (relative, content) in app.Files)
        {
            var path = Path.Combine(workspace.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content, cancellationToken);
        }

        var start = workspace.DotnetStartInfo(Path.Combine(workspace.Root, "app.dll"));
        start.Environment["DOTNET_STARTUP_HOOKS"] = HookPath;
        start.Environment["DOTNET_GCHeapHardLimit"] = $"0x{options.GcHeapLimitBytes:X}";

        // First line: the secrets, for the hook. The rest is the app's input.
        var stdin = JsonSerializer.Serialize(request.Secrets) + "\n" + request.Input;
        var result = await AppProcess.RunAsync(start, stdin, options.RunTimeout, cancellationToken);
        return new AppRunResult(
            result.TimedOut ? AppRunStatus.TimedOut : AppRunStatus.Completed,
            result.ExitCode,
            Clean(result.Output, request, AppLimits.MaxStdoutChars),
            Clean(result.Error, request, AppLimits.MaxStderrChars));
    }

    // A fresh NuGet folder per build: the disk is shared with every app and shell of this user.
    private static ProcessStartInfo BuildStartInfo(AppWorkspace workspace, string project, string output)
    {
        var start = workspace.DotnetStartInfo(
            "build", project, "--configuration", "Release", "--output", output, "--disable-build-servers",
            "-p:PublishAot=false", "-p:UseSharedCompilation=false",
            "-p:StartupHookSupport=true", "-clp:ErrorsOnly", "--tl:off");
        start.Environment["NUGET_PACKAGES"] = Path.Combine(workspace.Root, "packages");
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        return start;
    }

    private static AppRunResult Busy() =>
        new(AppRunStatus.Busy, -1, "", "Another app is building or running. Try again shortly.");

    private static string Clean(AppCapture capture, AppRunRequest request, int maxChars) =>
        AppOutput.Clean(capture.Text, request.Secrets.Values, maxChars, capture.Cut);

    public void Dispose() => _gate.Dispose();
}
