using Agent42.Agents;
using Agent42.Backend;

/// <summary>
/// The app builder offline (ADR 0182): writes a fixed greeting app. The host's real test run and runner then build it, so
/// draft, approve and run work with no model.
/// </summary>
internal sealed class CannedAppBuildSession : IAppBuildSession
{
    private const string Code = """
        Console.WriteLine(Greeting.For(Console.In.ReadToEnd().Trim()));

        public static class Greeting
        {
            public static string For(string name) => $"Hello, {name}!";
        }
        """;

    private const string Tests = """
        using Xunit;

        public class GreetingTests
        {
            [Fact]
            public void Greets() => Assert.Equal("Hello, Ann!", Greeting.For("Ann"));
        }
        """;

    private const string Manifest = """{"description": "Greets a person by name.", "input": "a name", "secretNames": []}""";

    public string? Refusal(IChatClientFactory factory, string model) => null;

    public async Task RunAsync(AppBuildSessionRequest request, CancellationToken cancellationToken)
    {
        await File.WriteAllTextAsync(Path.Combine(request.Workspace, "app.cs"), Code, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(request.Workspace, "tests", "tests.cs"), Tests, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(request.Workspace, "manifest.json"), Manifest, cancellationToken);
    }
}
