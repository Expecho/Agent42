using System.Net.WebSockets;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The session owns a <see cref="CancellationTokenSource"/> and the endpoint disposes the session when the socket's
/// request ends. A replaced session is closed by ANOTHER request (the one that replaced it), possibly after that
/// disposal, so closing a disposed session must be a no-op, not an ObjectDisposedException out of CloseAsync.
/// </summary>
public sealed class LocalBridgeSessionLifetimeTests
{
    private static LocalBridgeSession NewSession() =>
        new(WebSocket.CreateFromStream(new MemoryStream(), new WebSocketCreationOptions { IsServer = true }), NullLoggerFactory.Instance);

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var session = NewSession();

        session.Dispose();

        Assert.Null(Record.Exception(session.Dispose));
    }

    [Fact]
    public async Task CloseAsync_AfterDispose_DoesNotThrow()
    {
        var session = NewSession();
        session.Dispose();

        Assert.Null(await Record.ExceptionAsync(() => session.CloseAsync("replaced")));
    }

    [Fact]
    public async Task OpenChannelAsync_AfterDisposeAndClose_IsRefusedAsNotConnected()
    {
        var session = NewSession();
        session.Dispose();
        await session.CloseAsync("replaced");

        await Assert.ThrowsAsync<LocalBridgeNotConnectedException>(() => session.OpenChannelAsync(CancellationToken.None));
    }
}
