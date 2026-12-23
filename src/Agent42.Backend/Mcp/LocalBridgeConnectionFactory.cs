using Agent42.Agents;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agent42.Backend;

/// <summary>
/// Thrown when a <see cref="McpAuthMode.LocalBridge"/> server has no live helper socket (ADR 0076). Thrown
/// <b>immediately</b>, so the tool provider skips the server without spending its connect budget, and
/// curated by <see cref="McpConnectionTester"/> into "local bridge not connected" — the user's next step
/// is to start the helper, not to fix a URL.
/// </summary>
public sealed class LocalBridgeNotConnectedException()
    : InvalidOperationException("The local bridge for this MCP server is not connected.");

/// <summary>
/// <see cref="IMcpConnectionFactory"/> decorator (ADR 0076): a <see cref="McpAuthMode.LocalBridge"/> server
/// is reached over a channel of its live bridge socket; every other mode goes to the inner factory
/// unchanged. The backend stays the MCP client — the channel is just a transport, so
/// <c>McpClient.CreateAsync</c> + <c>ListToolsAsync</c> run exactly as in <see cref="McpConnectionFactory"/>.
///
/// <para>Registered <b>after</b> the inner factory in both hosts (it resolves the previous registration);
/// <c>Hosts_RegisterLocalBridge</c> pins that order.</para>
/// </summary>
public sealed class LocalBridgeConnectionFactory : IMcpConnectionFactory
{
    private readonly IMcpConnectionFactory _inner;
    private readonly LocalBridgeRegistry _registry;
    private readonly ILoggerFactory _loggerFactory;

    private readonly ReplicaBridgeClient? _remote;

    /// <summary>With a <paramref name="remote"/> client, a helper whose socket another replica holds is reached through that replica (ADR 0180).</summary>
    public LocalBridgeConnectionFactory(
        IMcpConnectionFactory inner, LocalBridgeRegistry registry, ILoggerFactory loggerFactory, ReplicaBridgeClient? remote = null)
    {
        _remote = remote;
        _inner = inner;
        _registry = registry;
        _loggerFactory = loggerFactory;
    }

    public async Task<McpServerConnection> ConnectAsync(
        StoredMcpServer server, McpConnectionSecrets secrets, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<McpAuthMode>(server.Auth, ignoreCase: true, out var mode) || mode != McpAuthMode.LocalBridge)
        {
            return await _inner.ConnectAsync(server, secrets, cancellationToken);
        }

        // No user id reaches this seam, so the socket is found by the key hash on the owner's own stored record
        // (see LocalBridgeRegistry). Not connected → throw at once, never wait out the caller's budget.
        var channel = await OpenChannelAsync(server, cancellationToken);

        // The same elicitation options as the remote path (ADR 0095). Over this stream transport the caller's
        // async local reaches the handler (measured on 2.2.0), so elicitations here route exactly.
        var router = new McpElicitationRouter();
        var client = await McpClient.CreateAsync(
            new ChannelClientTransport(server.Name, channel), McpElicitationClient.Options(router, server.AppsEnabled), _loggerFactory, cancellationToken);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            return McpClientAppClient.Connection(client, tools, router, server);
        }
        catch
        {
            // Mirrors McpConnectionFactory: connected but listing failed — close the channel before rethrowing.
            await client.DisposeAsync();
            throw;
        }
    }

    // This replica's own socket first; else the replica that holds it (ADR 0180); else not connected, at once.
    private async Task<ITransport> OpenChannelAsync(StoredMcpServer server, CancellationToken cancellationToken)
    {
        if (FindFor(server) is { } connection)
        {
            return await connection.OpenChannelAsync(cancellationToken);
        }

        if (server.BridgeKeyHash is { Length: > 0 } hash && _remote is not null && await _remote.OpenAsync(hash, cancellationToken) is { } remote)
        {
            return remote;
        }

        throw new LocalBridgeNotConnectedException();
    }

    private ILocalBridgeConnection? FindFor(StoredMcpServer server) =>
        server.BridgeKeyHash is { Length: > 0 } hash ? _registry.FindByKeyHash(hash) : null;

    // McpClient.CreateAsync takes an IClientTransport; the channel is already open, so "connect" hands it over.
    private sealed class ChannelClientTransport(string name, ITransport channel) : IClientTransport
    {
        public string Name => name;

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(channel);
    }
}
