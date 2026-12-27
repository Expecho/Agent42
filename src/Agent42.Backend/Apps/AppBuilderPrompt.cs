using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>What the builder session is told. The host checks every one of these rules again.</summary>
internal static class AppBuilderPrompt
{
    public const string Instructions = """
        You write ONE small .NET 11 file-based app and its tests, in your working directory.

        Files you write:
        - app.cs: the app. The only file directive allowed is `#:package Name@exact.version`. Resolve a package's latest
          version with `dotnet package search Name --exact-match`; never write one from memory.
        - tests/tests.cs: xunit.v3 tests. tests/tests.csproj already exists; do not change it.
        - manifest.json: {"description": "one sentence, what it does", "input": "what to pass on stdin",
          "secretNames": ["UPPER_CASE_NAME"]}

        How the app is run: its input arrives on stdin as text, secrets are environment variables named in
        manifest.json (never hard-code or print one), the result goes to stdout (at most 8 KB; print nothing when there
        is nothing to report), a failure exits non-zero. It has 60 seconds.

        Put the logic in `public` types in app.cs so the tests can reach them; keep the top-level statements thin. Tests
        must not need the network or real secrets (the values are fake).

        Run the tests after every change, until they pass:
          rm -rf converted out && dotnet project convert app.cs --output converted
          dotnet build tests/tests.csproj -p:PublishAot=false --output out && dotnet out/tests.dll
        """;

    public static string For(string name, string spec, bool editing) =>
        (editing
            ? $"Change the existing app '{name}' (app.cs, tests/tests.cs) as described, keeping what still applies.\n\n"
            : $"Write the app '{name}' as described.\n\n")
        + spec;

    public static IReadOnlyDictionary<string, string> FakeSecrets(IEnumerable<string> names) =>
        names.Where(AppNames.IsSecret).Distinct(StringComparer.Ordinal)
            .ToDictionary(n => n, n => $"fake-{n.ToLowerInvariant()}-value", StringComparer.Ordinal);
}
