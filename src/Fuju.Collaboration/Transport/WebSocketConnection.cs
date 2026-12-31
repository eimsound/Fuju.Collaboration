using System.Buffers;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace Fuju.Collaboration;

/// <summary>Sends each message as one binary WebSocket message and puts the parts of a received one together.</summary>
internal sealed class WebSocketConnection : QueuedConnection
{
    private const int FirstReadBytes = 4096;

    // Ours: long enough for the answer to cross a slow network, short enough for a window that is closing.
    private static readonly TimeSpan s_closeLimit = TimeSpan.FromSeconds(2);

    // Ours: a network that is gone is noticed within half a minute. The answer to a ping is read in turn with the
    // messages, so the time to wait for it is also how long an application may leave messages unreceived.
    private static readonly TimeSpan s_pingInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_pingTimeout = TimeSpan.FromSeconds(20); // Ours: see the interval.

    private readonly Lock _gate = new();
    private readonly WebSocket _socket;
    private readonly Task _reading;
    private Task? _closing;

    public WebSocketConnection(WebSocket socket, int maxMessageBytes)
        : base(capacity: 1, Math.Min(maxMessageBytes, Array.MaxLength - 1))
    {
        _socket = socket;
        _reading = ReadAsync();
    }

    public static async Task<IConnection> ConnectAsync(Uri address, int maxMessageBytes, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            // In a browser the system keeps the connection alive, and these options are not supported.
            if (!OperatingSystem.IsBrowser())
            {
                socket.Options.KeepAliveInterval = s_pingInterval;
                socket.Options.KeepAliveTimeout = s_pingTimeout;
            }
            await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
            return new WebSocketConnection(socket, maxMessageBytes);
        }
        catch (Exception e)
        {
            socket.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            // The rest of the address may hold an invitation.
            throw new IOException($"Could not connect to {address.Host}.", e);
        }
    }

    public override ValueTask DisposeAsync()
    {
        EndHere();
        lock (_gate) _closing ??= Task.Run(CloseAsync);
        return new ValueTask(_closing);
    }

    protected override ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        _socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);

    // The only reader of the socket. It queues whole messages until the connection ends and then discards what still
    // arrives, up to the other side's close frame. Closing without having read that far would reset the network
    // connection, and the other side could lose messages it has not read yet.
    private async Task ReadAsync()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FirstReadBytes);
        int length = 0;
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult part =
                    await _socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close) break;
                length += part.Count;
                if (Ended)
                {
                    length = 0;
                }
                else if (part.MessageType != WebSocketMessageType.Binary)
                {
                    await RefuseAsync(WebSocketCloseStatus.InvalidMessageType, "A message was text, not bytes.").ConfigureAwait(false);
                }
                else if (length > MaxMessageBytes)
                {
                    await RefuseAsync(WebSocketCloseStatus.MessageTooBig, $"A message was longer than {MaxMessageBytes} bytes.")
                        .ConfigureAwait(false);
                }
                else if (part.EndOfMessage)
                {
                    byte[] message = buffer.AsSpan(0, length).ToArray();
                    length = 0;
                    buffer = Resize(buffer, 0, FirstReadBytes);
                    try
                    {
                        await QueueAsync(message).ConfigureAwait(false);
                    }
                    catch (ChannelClosedException)
                    {
                        // Disposed while the message waited for room.
                    }
                }
                else if (length == buffer.Length)
                {
                    buffer = Resize(buffer, length, (int)Math.Min(length * 2L, Array.MaxLength));
                }
            }

            End(Failure(_socket.CloseStatus, _socket.CloseStatusDescription));
            if (_socket.State == WebSocketState.CloseReceived)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            End(new IOException("The connection broke.", e));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // The other side broke the rules of the connection. It learns why, and this side's receive fails.
    private Task RefuseAsync(WebSocketCloseStatus status, string reason)
    {
        End(new IOException(reason, new InvalidDataException(reason)));
        return _socket.CloseOutputAsync(status, reason, CancellationToken.None);
    }

    private async Task CloseAsync()
    {
        try
        {
            try
            {
                using var limit = new CancellationTokenSource(s_closeLimit);
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
                await _reading.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // It had already broken, or the other side does not answer. Disposing a web server's socket would leave a
                // send that is still waiting to wait on; only this ends it.
                _socket.Abort();
            }
            _socket.Dispose();
        }
        catch (Exception)
        {
            // The web server has ended the request and taken the socket back.
        }
    }

    private static IOException? Failure(WebSocketCloseStatus? status, string? reason) =>
        status is null or WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable or WebSocketCloseStatus.Empty
            ? null
            : new IOException($"The other side closed the connection with status {(int)status}. {reason}");

    private static byte[] Resize(byte[] buffer, int used, int size)
    {
        if (buffer.Length == size) return buffer;
        byte[] resized = ArrayPool<byte>.Shared.Rent(size);
        buffer.AsSpan(0, used).CopyTo(resized);
        ArrayPool<byte>.Shared.Return(buffer);
        return resized;
    }
}
