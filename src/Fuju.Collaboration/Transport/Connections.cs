using System.Net.WebSockets;

namespace Fuju.Collaboration;

/// <summary>Makes the connections that come with the library. An application can also implement <see cref="IConnection"/>.</summary>
public static class Connections
{
    private const int DefaultMaxMessageBytes = 1024 * 1024;

    /// <summary>
    /// Makes the two ends of a connection within this process, for participants that share one and for tests.
    /// </summary>
    /// <param name="capacity">How many messages may wait in each direction. A send waits while that many do.</param>
    /// <param name="maxMessageBytes">The length in bytes of the longest message.</param>
    public static (IConnection First, IConnection Second) Pair(int capacity = 64, int maxMessageBytes = DefaultMaxMessageBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageBytes, 1);
        return MemoryConnection.Pair(capacity, maxMessageBytes);
    }

    /// <summary>
    /// Connects to a WebSocket over TLS. The certificate is checked as the system checks any other. An application that
    /// has to set headers, credentials or a proxy connects a <see cref="ClientWebSocket"/> itself and passes it to
    /// <see cref="FromWebSocket"/>.
    /// </summary>
    /// <remarks>
    /// The connection breaks when the server has not answered for about half a minute. The answers arrive in turn with
    /// the messages, so an application that leaves messages unreceived for that long loses the connection too.
    /// </remarks>
    /// <param name="address">An absolute address that begins with wss://. Unencrypted connections are refused.</param>
    /// <param name="cancellationToken">Abandons the attempt.</param>
    /// <exception cref="ArgumentException">The address is not a wss address.</exception>
    /// <exception cref="IOException">The connection could not be made.</exception>
    public static Task<IConnection> ConnectAsync(Uri address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeWss)
            throw new ArgumentException("The address must begin with wss://.", nameof(address));
        return WebSocketConnection.ConnectAsync(address, DefaultMaxMessageBytes, cancellationToken);
    }

    /// <summary>
    /// Uses a WebSocket that is already connected, at either end, such as one that ASP.NET Core has accepted. The
    /// application has settled encryption and who is at the other end before it calls this.
    /// </summary>
    /// <remarks>
    /// The connection owns the socket from here on: it alone reads and writes it, and disposing the connection closes
    /// it. In ASP.NET Core the request has to stay open for as long as the connection is in use. A peer that vanishes
    /// without closing is noticed as the socket's keep-alive settings say, which are the application's to choose.
    /// </remarks>
    /// <param name="socket">An open socket on which no receive is under way.</param>
    /// <param name="maxMessageBytes">
    /// The length in bytes of the longest message. A longer one from the other side ends the connection.
    /// </param>
    /// <exception cref="ArgumentException">The socket is not open.</exception>
    public static IConnection FromWebSocket(WebSocket socket, int maxMessageBytes = DefaultMaxMessageBytes)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageBytes, 1);
        if (socket.State != WebSocketState.Open) throw new ArgumentException("The socket is not open.", nameof(socket));
        return new WebSocketConnection(socket, maxMessageBytes);
    }
}
