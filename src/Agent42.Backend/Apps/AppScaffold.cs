namespace Agent42.Backend;

/// <summary>
/// The files around an app: the guards against inherited MSBuild files and the test project. The builder's workspace and
/// the host's own test run use the SAME layout: <c>app.cs</c>, <c>tests/tests.cs</c>, <c>tests/tests.csproj</c>.
/// </summary>
internal static class AppScaffold
{
    private const string TestProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <OutputType>Exe</OutputType>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="../converted/app.csproj" />
            <PackageReference Include="xunit.v3" Version="4.0.4" />
          </ItemGroup>
        </Project>
        """;

    // Empty files stop MSBuild from importing whatever lies higher up the tree.
    public static async Task IsolateAsync(string root, CancellationToken cancellationToken)
    {
        foreach (var name in (string[])["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"])
        {
            await File.WriteAllTextAsync(Path.Combine(root, name), "<Project />", cancellationToken);
        }
    }

    public static async Task WriteAsync(string root, string? code, string? tests, CancellationToken cancellationToken)
    {
        await IsolateAsync(root, cancellationToken);
        var testRoot = Directory.CreateDirectory(Path.Combine(root, "tests")).FullName;
        await File.WriteAllTextAsync(Path.Combine(testRoot, "tests.csproj"), TestProject, cancellationToken);
        if (code is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(root, "app.cs"), code, cancellationToken);
        }

        if (tests is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(testRoot, "tests.cs"), tests, cancellationToken);
        }
    }
}
