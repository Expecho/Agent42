namespace Agent42.Agents;

/// <summary>The limits of user apps (ADR 0182).</summary>
public static class AppLimits
{
    public const int MaxApps = 10;
    public const int MaxCodeBytes = 32 * 1024;
    public const int MaxSecretNamesPerApp = 10;
    public const int MinSecretValueLength = 8;
    public const int MaxSecretValueLength = 4096;
    public const int MaxStdoutChars = 8 * 1024;
    public const int MaxStderrChars = 2 * 1024;
}
