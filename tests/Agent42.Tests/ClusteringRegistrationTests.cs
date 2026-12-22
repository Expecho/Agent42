using System.Net;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans.Clustering.Cosmos;
using Orleans.Configuration;
using Orleans.Hosting;

namespace Agent42.Tests;

/// <summary>
/// ADR 0174: what <see cref="ClusteringRegistration.UseClustering"/> configures, read back from the built host's options. Nothing
/// starts, so no Cosmos, Postgres or network is touched (the Cosmos membership path has no CI emulator, so this is the coverage
/// it gets).
/// </summary>
public sealed class ClusteringRegistrationTests
{
    private static IHost Build(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        // What AddPostgres registers; the options resolve it lazily, and nothing connects until the silo starts.
        builder.Services.AddSingleton(Npgsql.NpgsqlDataSource.Create("Host=unused"));
        builder.UseOrleans(silo => silo.UseClustering(builder.Configuration));
        return builder.Build();
    }

    private static T Options<T>(IHost host) where T : class => host.Services.GetRequiredService<IOptions<T>>().Value;

    [Fact]
    public void ClusterIdentity_ServiceId_IsPinned()
    {
        // The value UseLocalhostClustering() left in force (spike S0). Postgres grain state and both reminder tables are
        // filtered by it, so changing it hides every stored row.
        using var host = Build([]);

        var cluster = Options<ClusterOptions>(host);
        Assert.Equal("default", cluster.ServiceId);
        Assert.Equal("default", ClusteringRegistration.ServiceId);
        Assert.Equal(ClusteringRegistration.ClusterId, cluster.ClusterId);
    }

    [Fact]
    public void SiloName_IsTheReplicaId()
    {
        // A membership entry named X must map straight to "work owned by replica X" (spike S2(b)).
        using var host = Build([]);

        Assert.Equal(ReplicaName.Current, Options<SiloOptions>(host).SiloName);
        Assert.Equal(ReplicaName.Current, new EnvironmentReplicaIdentity().ReplicaId);
    }

    [Fact]
    public void Registration_SelectsProviderByConfig_AzureIsCosmos()
    {
        using var host = Build([]);

        var cosmos = Options<CosmosClusteringOptions>(host);
        Assert.Equal(ClusteringRegistration.CosmosDatabase, cosmos.DatabaseName);
        Assert.Equal(ClusteringRegistration.CosmosContainer, cosmos.ContainerName);
        Assert.False(cosmos.IsResourceCreationEnabled); // the AAD data-plane role cannot create containers
    }

    [Fact]
    public void Registration_SelectsProviderByConfig_LocalIsPostgres()
    {
        using var host = Build(new() { ["Storage:Provider"] = "local" });

        Assert.True(IsConfigured<AdoNetClusteringSiloOptions>(host));
        Assert.False(IsConfigured<CosmosClusteringOptions>(host));
    }

    // IOptions<T> resolves for any T, so "was this provider chosen" is whether something configures its options.
    private static bool IsConfigured<T>(IHost host) where T : class => host.Services.GetServices<IConfigureOptions<T>>().Any();

    [Fact]
    public void Registration_ExplicitProviderType_LeavesClusteringToAspire()
    {
        using var host = Build(new() { [ClusteringRegistration.ProviderTypeKey] = "Development" });

        Assert.NotEqual(ClusteringRegistration.ClusterId, Options<ClusterOptions>(host).ClusterId);
        Assert.False(IsConfigured<CosmosClusteringOptions>(host));
        Assert.False(IsConfigured<AdoNetClusteringSiloOptions>(host));
    }

    [Fact]
    public void Registration_AdvertisesConfiguredEndpoints()
    {
        using var host = Build(new()
        {
            [ClusteringRegistration.AdvertisedIpKey] = "100.100.1.2",
            ["Orleans:SiloPort"] = "12345",
            ["Orleans:GatewayPort"] = "23456",
        });

        var endpoints = Options<EndpointOptions>(host);
        Assert.Equal(IPAddress.Parse("100.100.1.2"), endpoints.AdvertisedIPAddress);
        Assert.Equal(12345, endpoints.SiloPort);
        Assert.Equal(23456, endpoints.GatewayPort);
        // Listens on every interface: the advertised address is a pod IP, not the address the process binds.
        Assert.Equal(IPAddress.Any, endpoints.SiloListeningEndpoint?.Address);
    }

    [Fact]
    public void Registration_DefaultPorts_AreTheOrleansConventions()
    {
        using var host = Build(new() { [ClusteringRegistration.AdvertisedIpKey] = "10.0.0.5" });

        Assert.Equal(11111, Options<EndpointOptions>(host).SiloPort);
        Assert.Equal(30000, Options<EndpointOptions>(host).GatewayPort);
    }

    [Fact]
    public void AdvertisedAddress_PrefersConfig_ThenFirstNonLoopbackIPv4_ThenLoopback()
    {
        IPAddress[] candidates = [IPAddress.Parse("fe80::1"), IPAddress.Loopback, IPAddress.Parse("100.100.195.203"), IPAddress.Parse("10.0.0.9")];

        Assert.Equal(IPAddress.Parse("1.2.3.4"), ClusteringRegistration.ResolveAdvertisedAddress("1.2.3.4", candidates));
        Assert.Equal(IPAddress.Parse("100.100.195.203"), ClusteringRegistration.ResolveAdvertisedAddress(null, candidates));
        Assert.Equal(IPAddress.Parse("100.100.195.203"), ClusteringRegistration.ResolveAdvertisedAddress("not-an-ip", candidates));
        Assert.Equal(IPAddress.Loopback, ClusteringRegistration.ResolveAdvertisedAddress(null, [IPAddress.IPv6Loopback, IPAddress.Loopback]));
    }
}
