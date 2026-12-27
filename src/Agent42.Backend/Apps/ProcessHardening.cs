using System.Runtime.InteropServices;

namespace Agent42.Backend;

/// <summary>
/// Marks this process non-dumpable on Linux, so a child running as the same user (a user app, a Copilot shell) cannot
/// read <c>/proc/&lt;pid&gt;/environ</c>, <c>maps</c> or <c>mem</c> (ADR 0182). The flag resets on exec, so children
/// are unaffected. It is hardening, not a boundary: app code can still call the app on localhost.
/// </summary>
public static class ProcessHardening
{
    private const int PrSetDumpable = 4;

    /// <summary>Sets the flag; a no-op off Linux. Returns whether the process is now non-dumpable.</summary>
    public static bool MakeNonDumpable() => OperatingSystem.IsLinux() && prctl(PrSetDumpable, 0, 0, 0, 0) == 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
