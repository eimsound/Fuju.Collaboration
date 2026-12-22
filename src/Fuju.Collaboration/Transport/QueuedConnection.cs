using System.Threading.Channels;

namespace Fuju.Collaboration;

/// <summary>
/// What the library's connections have in common: received messages wait in a bounded queue, one send and one receive run
/// at a time, and the end of the connection wakes both.
/// </summary>
internal abstract class QueuedConnection(int capacity, int maxMessageBytes) : IConnection
{
    private readonly Channel<byte[]> _received = Channel.CreateBounded<byte[]>(capacity);
    private bool _sending;
    private bool _receiving;
    private volatile bool _ended;

    public int MaxMessageBytes { get; } = maxMessageBytes;

    /// <summary>Whether <see cref="End"/> was called. Messages that were queued before may still wait.</summary>
    protected bool Ended => _ended;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(message.Length, MaxMessageBytes, nameof(message));
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _sending, true)) throw new InvalidOperationException("Another send is under way.");
        try
        {
            if (!_ended) await WriteAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("The connection has ended.", e);
        }
        finally
        {
            Volatile.Write(ref _sending, false);
        }
        // Also when the write reported nothing: a web server completes the writes of a connection that was lost.
        if (_ended) throw new IOException("The connection has ended.");
    }

    public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _receiving, true)) throw new InvalidOperationException("Another receive is under way.");
        try
        {
            while (await _received.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                if (_received.Reader.TryRead(out byte[]? message)) return new ReadOnlyMemory<byte>(message);
            return null;
        }
        finally
        {
            Volatile.Write(ref _receiving, false);
        }
    }

    public abstract ValueTask DisposeAsync();

    /// <summary>Hands the message over. The memory is the caller's again once this completes.</summary>
    protected abstract ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken);

    /// <summary>Queues a message that nothing else refers to, waiting for room.</summary>
    /// <exception cref="ChannelClosedException">The connection has ended.</exception>
    protected ValueTask QueueAsync(byte[] message, CancellationToken cancellationToken = default) =>
        _received.Writer.WriteAsync(message, cancellationToken);

    /// <summary>
    /// Ends the connection. A receive still returns what is queued, then null, or fails with
    /// <paramref name="failure"/>. The first end counts.
    /// </summary>
    protected void End(IOException? failure = null)
    {
        _ended = true;
        _received.Writer.TryComplete(failure);
    }

    /// <summary>Ends the connection from this side, which has no use for what is still queued.</summary>
    protected void EndHere()
    {
        End();
        while (_received.Reader.TryRead(out _)) { }
    }
}
