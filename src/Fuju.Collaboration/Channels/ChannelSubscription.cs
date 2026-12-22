namespace Fuju.Collaboration;

/// <summary>
/// One subscription of this session to a channel's target. It ends when it is disposed, when the host withdraws the
/// permission or closes the channel, and when the connection is lost. An ended subscription never resumes: subscribe
/// again, which gives a new number. Messages of the old one that arrive late are not handled.
/// </summary>
public sealed class ChannelSubscription : IAsyncDisposable
{
    private readonly Session _session;
    private readonly IChannelLink? _link;
    private readonly Func<string, ReadOnlyMemory<byte>, bool> _handle;
    private readonly ChannelCalls _calls = new();
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAsyncDisposable? _receiver;

    // Guards the event. No handler runs while it is held.
    private readonly Lock _gate = new();
    private Action? _ended;
    private bool _announced;

    // handle takes one message with its source, and returns false when the bytes are not in the channel's format.
    internal ChannelSubscription(Session session, string channel, string target, long number, IChannelLink? link,
        Func<string, ReadOnlyMemory<byte>, bool> handle) =>
        (_session, Channel, Target, Number, _link, _handle) = (session, channel, target, number, link, handle);

    /// <summary>The channel's name.</summary>
    public string Channel { get; }

    /// <summary>The target.</summary>
    public string Target { get; }

    /// <summary>The subscription's number. The session never uses it again.</summary>
    public long Number { get; }

    /// <summary>Whether messages still arrive.</summary>
    public bool IsActive => End == ChannelEnd.None;

    /// <summary>Why it ended, or <see cref="ChannelEnd.None"/> while it has not.</summary>
    public ChannelEnd End => _calls.End;

    /// <summary>
    /// Raised once, where the session raises its events, when the subscription has ended for any reason and its last
    /// message has been handled: whatever the application still holds of it can be cleared here. <see cref="End"/> says
    /// why. A handler added later is called at once.
    /// </summary>
    public event Action? Ended
    {
        add
        {
            lock (_gate)
            {
                if (!_announced)
                {
                    _ended += value;
                    return;
                }
            }
            value?.Invoke();
        }
        remove
        {
            lock (_gate) _ended -= value;
        }
    }

    /// <summary>
    /// Leaves the channel. No message is handled from now on, except one that is being handled already, and the host stops
    /// sending. Completes when that one is finished and the receiving end of the application's own link has stopped, so
    /// the handler of a message must not wait for it.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _session.Leave(this, ChannelEnd.Left);
        return new ValueTask(_stopped.Task);
    }

    // Completes when the host has permitted it, and fails when it ends before.
    internal Task Opened => _opened.Task;

    // The host has permitted it. No lock is held.
    internal void Open(ReadOnlyMemory<byte> offer)
    {
        if (_link is not null)
        {
            if (!_calls.TryBegin()) return;
            try
            {
                _receiver = _link.OpenReceiver(new ChannelBinding(_session.Participant, Channel, Target, Number), offer,
                    data => Receive("", data), () => _session.Leave(this, ChannelEnd.Link));
            }
            catch (Exception exception)
            {
                _opened.TrySetException(exception);
                _session.Leave(this, ChannelEnd.Link);
            }
            finally
            {
                Complete();
            }
        }
        _opened.TrySetResult();
    }

    // One message, on the session's connection or from any thread of the application's own link. No lock is held.
    internal void Receive(string source, ReadOnlyMemory<byte> data)
    {
        if (!_calls.TryBegin()) return;
        try
        {
            if (!_handle(source, data)) _session.Leave(this, ChannelEnd.Format);
        }
        finally
        {
            Complete();
        }
    }

    // No message is handled from now on. Under the session's lock. True when the application can be told: no message is
    // being handled. Otherwise the last of them sees to it.
    internal bool Stop(ChannelEnd reason)
    {
        if (!_calls.TryEnd(reason, out bool quiet)) return false;
        _opened.TrySetException(new ChannelException(reason));
        _ = _opened.Task.Exception; // Observed: whoever subscribed may have stopped waiting.
        if (quiet) ChannelCalls.Stop(_receiver, _stopped);
        return quiet;
    }

    // Tells the application. In the session's turn.
    internal void Announce()
    {
        Action? ended;
        lock (_gate)
        {
            _announced = true;
            (ended, _ended) = (_ended, null);
        }
        ended?.Invoke();
    }

    private void Complete()
    {
        if (!_calls.Complete()) return;
        ChannelCalls.Stop(_receiver, _stopped);
        _session.Tell(Announce);
    }
}
