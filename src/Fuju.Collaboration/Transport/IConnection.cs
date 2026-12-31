namespace Fuju.Collaboration;

/// <summary>
/// Carries messages of bytes between two participants, both ways. Messages arrive whole, once and in the order they were
/// sent. A connection that can no longer do that ends.
/// </summary>
/// <remarks>
/// <para>
/// An application can implement this interface over a transport of its own. Encrypting the messages and knowing who is at
/// the other end are then its work: nothing in a message proves who sent it.
/// </para>
/// <para>
/// One send and one receive may be under way at the same time, started from any thread. A second send, or a second
/// receive, starts only after the one before it has completed.
/// </para>
/// </remarks>
public interface IConnection : IAsyncDisposable
{
    /// <summary>The length in bytes of the longest message that this end sends or accepts.</summary>
    int MaxMessageBytes { get; }

    /// <summary>
    /// Sends one message, which may be empty. It waits while the connection has no room. Completion means that the
    /// connection has taken the message over, not that the other side has received it.
    /// </summary>
    /// <param name="message">Borrowed until the send completes. Afterwards the caller may reuse the memory.</param>
    /// <param name="cancellationToken">
    /// Abandons the send. Either nothing of the message was sent and the connection goes on, or the connection ends,
    /// because a message that has partly left cannot be taken back.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The message is longer than <see cref="MaxMessageBytes"/>.</exception>
    /// <exception cref="IOException">The connection has ended. Whether the message arrived is not known.</exception>
    ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for the next message. Returns null once the connection was closed, by the other side after everything it
    /// had sent was received, or by this side's <see cref="IAsyncDisposable.DisposeAsync"/>. An empty message is empty
    /// memory, not null.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait. No message is lost: the next receive returns it.</param>
    /// <returns>The message, in memory that belongs to the caller and that the connection never touches again.</returns>
    /// <exception cref="IOException">
    /// The connection broke. Messages may have been lost. An <see cref="InvalidDataException"/> as its cause says that the
    /// other side sent something the connection does not take, which is told apart as <see cref="ConnectionEnd.BadMessage"/>.
    /// </exception>
    ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default);
}
