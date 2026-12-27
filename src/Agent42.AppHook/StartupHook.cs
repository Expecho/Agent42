// No namespace and this exact name: the runtime looks for a type called StartupHook with a static Initialize().
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

/// <summary>
/// Runs inside a user app before its first line (ADR 0182): makes the process non-dumpable, then takes the app's secrets
/// from the FIRST line of stdin and sets them as in-process environment variables. They are therefore never in the
/// process environment block. The rest of stdin is the app's input.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        // The app's own children must not run this hook: they would swallow a line of their stdin.
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        if (OperatingSystem.IsLinux() && prctl(4 /* PR_SET_DUMPABLE */, 0, 0, 0, 0) != 0)
        {
            Environment.FailFast("Could not make the app process non-dumpable.");
        }

        using var document = JsonDocument.Parse(ReadFirstLine(Console.OpenStandardInput()));
        foreach (var secret in document.RootElement.EnumerateObject())
        {
            Environment.SetEnvironmentVariable(secret.Name, secret.Value.GetString());
        }
    }

    // Byte by byte: a buffered reader would swallow the start of the app's input.
    private static string ReadFirstLine(Stream stdin)
    {
        var line = new MemoryStream();
        for (var next = stdin.ReadByte(); next is not (-1 or '\n'); next = stdin.ReadByte())
        {
            line.WriteByte((byte)next);
        }

        return Encoding.UTF8.GetString(line.ToArray());
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
