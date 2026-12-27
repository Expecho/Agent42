using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Agent42.Agents;

/// <summary>One version of an app: everything a reviewer approves, plus the output of the host's test run.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.AppVersion")]
public sealed record AppVersion
{
    [Id(0)] public string Code { get; init; } = "";
    [Id(1)] public string Tests { get; init; } = "";
    [Id(2)] public string Description { get; init; } = "";
    [Id(3)] public string InputSchema { get; init; } = "";
    [Id(4)] public List<string> SecretNames { get; init; } = [];
    [Id(5)] public string TestOutput { get; init; } = "";
    [Id(6)] public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Covers what is approved: code, tests, description, input schema and secret names.</summary>
    public string Hash => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
        new object[] { Code, Tests, Description, InputSchema, (SecretNames ?? []).Order(StringComparer.Ordinal).ToArray() }))));

    /// <summary>Why this version cannot be stored, or null.</summary>
    public string? Problem() =>
        AppSourceValidation.Check(Code)
        ?? (Encoding.UTF8.GetByteCount(Tests) > AppLimits.MaxTestsBytes ? "The tests are too large." : null)
        ?? (Description.Length is 0 or > AppLimits.MaxDescriptionLength
            ? $"Give a description of at most {AppLimits.MaxDescriptionLength} characters."
            : null)
        ?? (InputSchema.Length > AppLimits.MaxInputSchemaLength ? "The input description is too long." : null)
        ?? SecretNamesProblem();

    private string? SecretNamesProblem() =>
        SecretNames.Count > AppLimits.MaxSecretNamesPerApp
            ? $"An app can use at most {AppLimits.MaxSecretNamesPerApp} secrets."
            : SecretNames.Find(n => !AppNames.IsSecret(n)) is { } bad ? $"'{bad}' is not a valid secret name." : null;
}

/// <summary>One app of one user: what runs now, what waits for review, and the last failed build.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.UserApp")]
public sealed record UserApp
{
    [Id(0)] public string Name { get; init; } = "";
    [Id(1)] public AppVersion? Approved { get; init; }
    [Id(2)] public AppVersion? Pending { get; init; }
    [Id(3)] public string? BuildError { get; init; }

    /// <summary>A failing schedule was already reported; cleared by the next success or approval.</summary>
    [Id(4)] public bool FailureReported { get; init; }
}

/// <summary>A user's apps, the names of the secrets that have a value, and the revision of the runnable set.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.UserAppsSnapshot")]
public sealed record UserAppsSnapshot(
    [property: Id(0)] List<UserApp> Apps,
    [property: Id(1)] List<string> SecretNames,
    [property: Id(2)] int Revision);

public enum AppDecisionResult
{
    Done,
    NotFound,

    /// <summary>The pending version is not the one the caller saw.</summary>
    Stale,
}
