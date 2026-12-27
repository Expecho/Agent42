using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>Valid app and secret names (ADR 0182). An app name ends up in a tool name, a secret name in a variable.</summary>
public static partial class AppNames
{
    private static readonly HashSet<string> ReservedSecrets = ["PATH", "HOME", "TMPDIR"];

    public static bool IsApp(string? name) => name is not null && App().IsMatch(name);

    public static bool IsSecret(string? name) =>
        name is not null && Secret().IsMatch(name) && !ReservedSecrets.Contains(name)
        && !name.StartsWith("DOTNET_", StringComparison.Ordinal);

    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,39}\z")]
    private static partial Regex App();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,59}\z")]
    private static partial Regex Secret();
}
