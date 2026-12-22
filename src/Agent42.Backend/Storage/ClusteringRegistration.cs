using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Agent42.Agents;
using Microsoft.Azure.Cosmos;
using Npgsql;
using Orleans.Clustering.Cosmos;
using Orleans.Configuration;
using Orleans.Hosting;

namespace Agent42.Backend;

/// <summary>
/// The silo's cluster membership and identity (ADR 0174): Cosmos for the Azure provider, Postgres for the local one, and the
/// Aspire resource's own clustering untouched. Replaces the bare <c>UseLocalhostClustering()</c>, under which every replica was
/// its own one-silo cluster.
///
/// <para>Called from <c>Program.cs</c> inside <c>UseOrleans</c>. Split into small methods on purpose (S3776/S138 are build
/// errors, ADR 0050), the <c>HindsightRegistration</c> shape.</para>
/// </summary>
public static class ClusteringRegistration
{
    /// <summary>
    /// A DATA KEY, never to be changed: <c>UseLocalhostClustering()</c> left <c>ServiceId</c> at "default" (spike S0), and Postgres
    /// grain state and both reminder tables are filtered by it. Pinning it keeps every stored row visible.
    /// </summary>
    public const string ServiceId = "default";

    /// <summary>Only partitions the membership table; changing it costs a one-time split brain, never data.</summary>
    public const string ClusterId = "agent42";

    /// <summary>The Cosmos membership container (partition key <c>/ClusterId</c>), pre-created in <c>cosmos.bicep</c>.</summary>
    public const string CosmosDatabase = "agent42";
    public const string CosmosContainer = "membership";

    public const string ProviderTypeKey = "Orleans:Clustering:ProviderType";
    public const string AdvertisedIpKey = "Orleans:AdvertisedIp";
    public const int DefaultSiloPort = 11111;
    public const int DefaultGatewayPort = 30000;

    public static void UseClustering(this ISiloBuilder silo, IConfiguration configuration)
    {
        // The Aspire Orleans resource (or any explicit provider) brings its own clustering and endpoints.
        if (!string.IsNullOrEmpty(configuration[ProviderTypeKey]))
        {
            return;
        }

        silo.UseClusterIdentity();
        silo.UseSiloEndpoints(configuration);
        if (StorageProviderSetting.Read(configuration) == StorageProvider.Local)
        {
            silo.UsePostgresClustering();
        }
        else
        {
            silo.UseCosmosMembership();
        }
    }

    public static void UseClusterIdentity(this ISiloBuilder silo)
    {
        silo.Configure<ClusterOptions>(o =>
        {
            o.ServiceId = ServiceId;
            o.ClusterId = ClusterId;
        });
        silo.Configure<SiloOptions>(o => o.SiloName = ReplicaName.Current);
    }

    // Silo-to-silo traffic is raw TCP between replicas, measured reachable by pod IP on ACA (spike S1(a)), so the silo
    // advertises its own address rather than 127.0.0.1 and listens on every interface.
    public static void UseSiloEndpoints(this ISiloBuilder silo, IConfiguration configuration)
    {
        var advertised = ResolveAdvertisedAddress(configuration[AdvertisedIpKey], NetworkAddresses);
        silo.ConfigureEndpoints(
            advertised,
            configuration.GetValue("Orleans:SiloPort", DefaultSiloPort),
            configuration.GetValue("Orleans:GatewayPort", DefaultGatewayPort),
            listenOnAnyHostAddress: true);
    }

    /// <summary>The configured address if valid, else the first non-loopback IPv4 address, else loopback.</summary>
    public static IPAddress ResolveAdvertisedAddress(string? configured, IEnumerable<IPAddress> candidates)
    {
        if (IPAddress.TryParse(configured, out var explicitAddress))
        {
            return explicitAddress;
        }

        return candidates.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            ?? IPAddress.Loopback;
    }

    private static IEnumerable<IPAddress> NetworkAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address));

    private static IPAddress ResolveAdvertisedAddress(string? configured, Func<IEnumerable<IPAddress>> candidates) =>
        ResolveAdvertisedAddress(configured, IPAddress.TryParse(configured, out _) ? [] : candidates());

    private static void UseCosmosMembership(this ISiloBuilder silo) =>
        silo.UseCosmosClustering(options =>
        {
            options.ConfigureCosmosClient(sp => ValueTask.FromResult(sp.GetRequiredService<CosmosClient>()));
            options.DatabaseName = CosmosDatabase;
            options.ContainerName = CosmosContainer;
            // Pre-created in Bicep: the data-plane AAD role cannot create containers (see UseAzureStorage).
            options.IsResourceCreationEnabled = false;
        });

    private static void UsePostgresClustering(this ISiloBuilder silo) =>
        silo.UseAdoNetClustering(options =>
            options.Configure<NpgsqlDataSource>((o, dataSource) =>
            {
                o.Invariant = "Npgsql";
                o.DataSource = dataSource;
            }));
}
