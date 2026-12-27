using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The real SDK: each distinct source costs one build.</summary>
public class AppRunnerTests
{
    private static readonly Dictionary<string, string> NoSecrets = [];

    private static Task<AppRunResult> RunAsync(
        DotnetAppRunner runner, string code, string input = "", Dictionary<string, string>? secrets = null) =>
        runner.RunAsync(new AppRunRequest(code, input, secrets ?? NoSecrets));

    [Fact]
    public async Task App_reads_its_input_and_only_its_declared_secrets()
    {
        Environment.SetEnvironmentVariable("A42_HOST_ONLY", "host-value");
        using var runner = new DotnetAppRunner(new AppRunnerOptions());

        var result = await RunAsync(runner, """
            #:package Humanizer.Core@2.14.1
            using Humanizer;
            Console.WriteLine("input=" + Console.In.ReadToEnd());
            Console.WriteLine("host=" + Environment.GetEnvironmentVariable("A42_HOST_ONLY"));
            Console.WriteLine("secret length=" + Environment.GetEnvironmentVariable("API_KEY")?.Length);
            Console.WriteLine(3.ToWords());
            """, "line one\nline two", new Dictionary<string, string> { ["API_KEY"] = "s3cret-value" });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(
            "input=line one\nline two\nhost=\nsecret length=12\nthree\n", result.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Secrets_are_masked_in_output_and_errors()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions());

        var result = await RunAsync(runner, """
            var key = Environment.GetEnvironmentVariable("API_KEY")!;
            Console.WriteLine(key);
            Console.WriteLine(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(key)));
            Console.Error.WriteLine(Uri.EscapeDataString(key));
            return 3;
            """, secrets: new Dictionary<string, string> { ["API_KEY"] = "p@ss word/\"x\"" });

        Assert.Equal(AppRunStatus.Completed, result.Status);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("***\n***\n", result.Output.ReplaceLineEndings("\n"));
        Assert.Equal("***", result.Error.Trim());
    }

    [Fact]
    public async Task A_run_past_its_time_is_killed_and_output_is_capped()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions { RunTimeout = TimeSpan.FromSeconds(5) });

        var result = await RunAsync(runner, """
            Console.WriteLine(new string('x', 100_000));
            Thread.Sleep(TimeSpan.FromMinutes(5));
            """);

        Assert.Equal(AppRunStatus.TimedOut, result.Status);
        Assert.EndsWith("[truncated]", result.Output);
        Assert.True(result.Output.Length < AppLimits.MaxStdoutChars + 20);
    }

    [Fact]
    public async Task A_compile_error_is_reported()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions());

        var result = await RunAsync(runner, "NotAThing();");

        Assert.Equal(AppRunStatus.BuildFailed, result.Status);
        Assert.Contains("CS0103", result.Error);
    }

    [Fact]
    public async Task A_second_run_is_told_the_runner_is_busy()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions { BusyWait = TimeSpan.FromMilliseconds(100) });
        var first = RunAsync(runner, "Thread.Sleep(3000);");

        var second = await RunAsync(runner, "Console.WriteLine();");

        Assert.Equal(AppRunStatus.Busy, second.Status);
        Assert.True((await first).Succeeded);
    }

    [Fact]
    public async Task A_refused_directive_never_builds()
    {
        using var runner = new DotnetAppRunner(new AppRunnerOptions());

        var result = await RunAsync(runner, "#:property A=b\nConsole.WriteLine();");

        Assert.Equal(AppRunStatus.Refused, result.Status);
    }

    [Fact]
    public async Task On_linux_a_child_cannot_read_the_app_process()
    {
        if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess)
        {
            return; // Root reads anything; prctl is Linux-only.
        }

        using var runner = new DotnetAppRunner(new AppRunnerOptions());

        var result = await RunAsync(runner, """
            System.Diagnostics.Process.Start("sh", ["-c",
                "head -c1 /proc/$PPID/environ >/dev/null 2>&1 && echo ENV-READABLE; " +
                "head -c1 /proc/$PPID/maps >/dev/null 2>&1 && echo MAPS-READABLE; echo probed"])!.WaitForExit();
            """, secrets: new Dictionary<string, string> { ["API_KEY"] = "s3cret-value" });

        Assert.Equal("probed", result.Output.Trim());
    }

    [Fact]
    public void Masking_happens_before_truncation()
    {
        var cleaned = AppOutput.Clean(new string('a', 40) + " supersecret tail", ["supersecret"], 46);

        Assert.DoesNotContain("super", cleaned);
    }

    [Fact]
    public void Masking_drops_a_half_secret_at_the_capture_cut()
    {
        var cleaned = AppOutput.Clean(new string('a', 40) + " supersecr", ["supersecret"], 100, captureCut: true);

        Assert.DoesNotContain("super", cleaned);
        Assert.EndsWith("[truncated]", cleaned);
    }
}
