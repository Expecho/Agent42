using System.Diagnostics;

namespace Agent42.Backend;

/// <summary>
/// A fresh temporary directory for one build or one run, deleted afterwards, and the minimal environment of the
/// processes started in it: nothing of the host's variables beyond what the OS and the SDK need.
/// </summary>
internal sealed class AppWorkspace : IDisposable
{
    // Needed to start a process and to find the SDK; none of them is a secret.
    private static readonly string[] PassThrough =
        ["PATH", "DOTNET_ROOT", "SystemRoot", "SystemDrive", "ComSpec", "PATHEXT", "ProgramFiles", "ProgramFiles(x86)", "ProgramData"];

    public AppWorkspace()
    {
        Root = Directory.CreateTempSubdirectory("a42app-").FullName;
        Home = Directory.CreateDirectory(Path.Combine(Root, "home")).FullName;
        Temp = Directory.CreateDirectory(Path.Combine(Root, "tmp")).FullName;
    }

    public string Root { get; }
    public string Home { get; }
    public string Temp { get; }

    public ProcessStartInfo DotnetStartInfo(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = Root };
        start.Environment.Clear();
        foreach (var name in PassThrough)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                start.Environment[name] = value;
            }
        }

        foreach (var name in (string[])["HOME", "USERPROFILE", "DOTNET_CLI_HOME", "APPDATA", "LOCALAPPDATA"])
        {
            start.Environment[name] = Home;
        }

        foreach (var name in (string[])["TMPDIR", "TEMP", "TMP"])
        {
            start.Environment[name] = Temp;
        }

        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        return start;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A detached process can still hold a file. The directory dies with the container.
        }
    }
}
