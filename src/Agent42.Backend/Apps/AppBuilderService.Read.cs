using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class AppBuilderService
{
    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web);

    private sealed record Manifest(string? Description, string? Input, List<string>? SecretNames);

    // What the session left behind. Sizes are checked before a file is read into memory.
    private static async Task<(AppVersion? Version, string? Problem)> ReadAsync(
        string root, CancellationToken cancellationToken)
    {
        var code = await ReadFileAsync(Path.Combine(root, "app.cs"), cancellationToken);
        var tests = await ReadFileAsync(Path.Combine(root, "tests", "tests.cs"), cancellationToken);
        var manifestText = await ReadFileAsync(Path.Combine(root, "manifest.json"), cancellationToken);
        if (code is null || tests is null || manifestText is null)
        {
            return (null, "The builder did not leave app.cs, tests/tests.cs and manifest.json behind.");
        }

        Manifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Manifest>(manifestText, ManifestOptions);
        }
        catch (JsonException)
        {
            return (null, "manifest.json is not valid.");
        }

        var version = new AppVersion
        {
            Code = code,
            Tests = tests,
            Description = manifest?.Description?.Trim() ?? "",
            InputSchema = manifest?.Input?.Trim() ?? "",
            SecretNames = [.. (manifest?.SecretNames ?? []).Distinct(StringComparer.Ordinal)],
            CreatedAt = DateTimeOffset.UtcNow,
        };
        return version.Problem() is { } problem ? (null, problem) : (version, null);
    }

    private static async Task<string?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        // A link could point anywhere this process can read.
        return file.Exists && file.LinkTarget is null && file.Length <= AppLimits.MaxCodeBytes
            ? await File.ReadAllTextAsync(path, cancellationToken)
            : null;
    }
}
