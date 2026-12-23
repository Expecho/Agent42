using System.Text.RegularExpressions;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// The Cosmos membership container is pre-created in Bicep (the AAD data-plane role cannot create containers), so a name or
/// partition key that drifts between the code, Bicep and the Aspire seed fails at silo start in prod only. Source-text guards in
/// the <see cref="InfraPortabilityTests"/> style: nothing here deploys anything.
/// </summary>
public sealed class ClusteringInfraTests
{
    [Fact]
    public void MembershipContainer_MatchesBicep()
    {
        var main = Read("infra", "main.bicep");

        Assert.Equal(ClusteringRegistration.CosmosContainer, Param(main, "cosmosMembershipContainerName"));
        Assert.Equal(ClusteringRegistration.CosmosDatabase, Param(main, "cosmosDatabaseName"));
        Assert.Contains("membershipContainerName: cosmosMembershipContainerName", main, StringComparison.Ordinal);
    }

    // Phase 4 (plan step 18): the pin is lifted, but the default stays one replica, min stays one, the ceiling is bounded, and the
    // HTTP scale rule is declared (its default equals what Container Apps applies anyway, so nothing changes until max is raised).
    [Fact]
    public void ReplicaScale_DefaultsToOne_IsBounded_AndDeclaresTheHttpRule()
    {
        var main = Read("infra", "main.bicep");
        var app = Read("infra", "modules", "container-app.bicep");

        Assert.Equal(1, IntParam(main, "maxReplicas"));
        Assert.Equal(1, IntParam(main, "minReplicas"));
        Assert.Matches(@"@maxValue\(10\)\s+param maxReplicas", main);
        Assert.Matches(@"@maxValue\(1\)\s+param minReplicas", main);
        Assert.Equal(10, IntParam(main, "httpScaleConcurrentRequests"));
        Assert.Contains("concurrentRequests: string(httpScaleConcurrentRequests)", app, StringComparison.Ordinal);
        Assert.Contains("httpScaleConcurrentRequests: httpScaleConcurrentRequests", main, StringComparison.Ordinal);
    }
    [Fact]
    public void MembershipContainer_IsPartitionedByClusterId_AsOrleansRequires()
    {
        var cosmos = Read("infra", "modules", "cosmos.bicep");

        var block = Regex.Match(cosmos, @"resource membershipContainer .*?\r?\n}\r?\n", RegexOptions.Singleline);
        Assert.True(block.Success, "cosmos.bicep declares no membershipContainer resource");
        Assert.Contains("paths: ['/ClusterId']", block.Value, StringComparison.Ordinal);
        Assert.Contains("name: membershipContainerName", block.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void MembershipContainer_IsSeededInTheAspireEmulator()
    {
        Assert.Contains(
            $"AddContainer(\"{ClusteringRegistration.CosmosContainer}\", \"/ClusterId\")",
            Read("src", "Agent42.AppHost", "AppHost.cs"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShutdownTimeouts_AreOrdered_BarrierUnderHostUnderPlatformGrace()
    {
        // barrier (20) < host ShutdownTimeout (50) < platform grace (60), or the host gives up before the barrier finishes or the
        // platform kills the process before the host does. Four files hold these numbers; this ties them together (ADR 0174).
        var barrier = new InFlightShutdownOptions().InterruptBudgetSeconds;
        var host = int.Parse(
            Regex.Match(Read("src", "Agent42.Backend", "Orleans", "InFlightShutdown.cs"), @"Shutdown:HostTimeoutSeconds"", (\d+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        var grace = int.Parse(
            Regex.Match(Read("infra", "modules", "container-app.bicep"), @"terminationGracePeriodSeconds: (\d+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);

        Assert.True(barrier < host && host < grace, $"barrier {barrier} < host {host} < grace {grace} must hold");
        foreach (var compose in new[] { "compose.yaml", "compose.azure.yaml" })
        {
            Assert.Contains($"stop_grace_period: {grace}s", Read(compose), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ServiceId_IsStillTheValueLocalhostClusteringLeft()
    {
        // The data-key pin (spike S0). If this ever needs to change, it is a migration, not an edit.
        Assert.Equal("default", ClusteringRegistration.ServiceId);
    }

    private static string Param(string bicep, string name)
    {
        var match = Regex.Match(bicep, $@"param {name} string = '([^']+)'");
        Assert.True(match.Success, $"main.bicep has no default for {name}");
        return match.Groups[1].Value;
    }

    private static int IntParam(string bicep, string name)
    {
        var match = Regex.Match(bicep, $@"param {name} int = (\d+)");
        Assert.True(match.Success, $"main.bicep has no int default for {name}");
        return int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Read(params string[] relativePath) =>
        File.ReadAllText(Path.Combine([RepoRoot(), .. relativePath]));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Agent42.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir is not null, "Could not locate repo root (Agent42.slnx) from " + AppContext.BaseDirectory);
        return dir!.FullName;
    }
}
