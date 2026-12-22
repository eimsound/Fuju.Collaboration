namespace Fuju.Collaboration;

/// <summary>One of two ends that put messages straight into each other's queue.</summary>
internal sealed class MemoryConnection : QueuedConnection
{
    private MemoryConnection _other = null!;

    private MemoryConnection(int capacity, int maxMessageBytes) : base(capacity, maxMessageBytes) { }

    public static (IConnection First, IConnection Second) Pair(int capacity, int maxMessageBytes)
    {
        var first = new MemoryConnection(capacity, maxMessageBytes);
        var second = new MemoryConnection(capacity, maxMessageBytes) { _other = first };
        first._other = second;
        return (first, second);
    }

    public override ValueTask DisposeAsync()
    {
        _other.End();
        EndHere();
        return ValueTask.CompletedTask;
    }

    protected override ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken) =>
        _other.QueueAsync(message.ToArray(), cancellationToken);
}
