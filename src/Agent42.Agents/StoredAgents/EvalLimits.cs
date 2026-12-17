using System.Text;

namespace Agent42.Agents;

/// <summary>The caps on eval cases and runs (ADR 0172). The registry grain enforces the storage caps; the runner the run caps.</summary>
public static class EvalLimits
{
    public const int MaxCasesPerAgent = 20;
    public const int MaxPromptChars = 4096;
    public const int MaxNameChars = 120;
    public const int MaxAssertionsPerCase = 10;
    public const int MaxAssertionValueChars = 500;
    public const int MaxAllowTools = 10;
    public const int MaxRepeats = 5;

    /// <summary>One request runs at most this many runs (cases x repeats).</summary>
    public const int MaxRunsPerRequest = 30;

    /// <summary>
    /// The total size of every agent's cases for one user. The cases live on the registry state, which is ONE grain
    /// document (ADR 0004's 2 MB Cosmos limit) shared by every agent of the user: a full document would refuse every
    /// registry write, including the API-key run path. This cap keeps cases a small fraction of it.
    /// </summary>
    public const int MaxTotalBytesPerUser = 256 * 1024;

    /// <summary>An estimate of the stored size of a case, in UTF-8 bytes of every string it holds.</summary>
    public static int SizeOf(EvalCase c)
    {
        var bytes = Encoding.UTF8.GetByteCount(c.Id ?? "") + Encoding.UTF8.GetByteCount(c.Name ?? "") + Encoding.UTF8.GetByteCount(c.Prompt ?? "");
        foreach (var a in c.Assertions ?? [])
        {
            bytes += 16 + Encoding.UTF8.GetByteCount(a.Kind ?? "") + Encoding.UTF8.GetByteCount(a.Tool ?? "") + Encoding.UTF8.GetByteCount(a.Value ?? "");
        }

        foreach (var t in c.AllowTools ?? [])
        {
            bytes += Encoding.UTF8.GetByteCount(t ?? "");
        }

        return bytes + 32;
    }

    /// <summary>The first reason a case may not be stored (shape and per-case caps), or null.</summary>
    public static string? Validate(EvalCase c)
        => ValidateHeader(c) ?? ValidateAllowTools(c) ?? ValidateAssertions(c);

    private static string? ValidateHeader(EvalCase c)
    {
        if (string.IsNullOrWhiteSpace(c.Name) || c.Name.Length > MaxNameChars)
        {
            return $"A case needs a name of at most {MaxNameChars} characters.";
        }

        if (string.IsNullOrWhiteSpace(c.Prompt) || c.Prompt.Length > MaxPromptChars)
        {
            return $"A case needs a prompt of at most {MaxPromptChars} characters.";
        }

        return c.Repeats is < 1 or > MaxRepeats ? $"Repeats must be between 1 and {MaxRepeats}." : null;
    }

    private static string? ValidateAllowTools(EvalCase c)
    {
        var allow = c.AllowTools ?? [];
        return allow.Count > MaxAllowTools || allow.Any(k => !AgentToolNarrowing.IsOptInShape(k))
            ? "allowTools accepts only mcp:{server}, mcp:{server}:{tool} and skill:{name} keys."
            : null;
    }

    private static string? ValidateAssertions(EvalCase c)
    {
        var assertions = c.Assertions ?? [];
        if (assertions.Count > MaxAssertionsPerCase)
        {
            return $"A case holds at most {MaxAssertionsPerCase} assertions.";
        }

        foreach (var a in assertions)
        {
            if (EvalAssertionEvaluator.Validate(a) is { } error)
            {
                return error;
            }

            if ((a.Value?.Length ?? 0) > MaxAssertionValueChars || (a.Tool?.Length ?? 0) > MaxAssertionValueChars)
            {
                return $"An assertion value holds at most {MaxAssertionValueChars} characters.";
            }
        }

        return null;
    }
}
