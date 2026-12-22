namespace Fuju.Collaboration;

/// <summary>
/// The host's end of a channel for one target, from <see cref="Host.Open{T}"/>. Only the host sends to the subscribers.
/// Participants may send to the host where the application permits it. Every member may be called from any thread.
/// </summary>
/// <typeparam name="T">The message.</typeparam>
public sealed class HostChannel<T> : IAsyncDisposable
{
    private readonly Host _host;
    private readonly ChannelEndpoint _endpoint;
    private readonly ICodec<T> _codec;

    internal HostChannel(Host host, ChannelEndpoint endpoint, ICodec<T> codec) =>
        (_host, _endpoint, _codec) = (host, endpoint, codec);

    /// <summary>The target.</summary>
    public string Target => _endpoint.Target;

    /// <summary>The participants subscribed now. Each has one subscription at a time.</summary>
    public IReadOnlyList<string> Subscribers =>
        Array.ConvertAll(_endpoint.Subscriptions, static subscription => subscription.Participant);

    /// <summary>
    /// Raised when a participant's subscription has begun: the moment to send them what they need to start with.
    /// </summary>
    public event Action<string>? Subscribed
    {
        add => _endpoint.Subscribed += value;
        remove => _endpoint.Subscribed -= value;
    }

    /// <summary>
    /// Raised when a participant's subscription has ended, for whatever reason. They may have subscribed again by then:
    /// <see cref="Subscribers"/> tells.
    /// </summary>
    public event Action<string>? Unsubscribed
    {
        add => _endpoint.Unsubscribed += value;
        remove => _endpoint.Unsubscribed -= value;
    }

    /// <summary>
    /// How far a participant is behind: how many messages wait to be sent to them, and how many have been skipped since the
    /// channel was opened. A message is skipped when a newer one of the same source takes its place, and when the
    /// subscription ends before it was sent. What a connection that breaks takes with it is not counted.
    /// </summary>
    /// <remarks>
    /// On a <see cref="SharedChannel{T}.Link"/> nothing waits here, and only what the link does not take is skipped. What
    /// becomes of the rest is the application's to count.
    /// </remarks>
    /// <param name="participant">The participant, whether subscribed now or not.</param>
    public (int Waiting, long Skipped) Backlog(string participant)
    {
        ArgumentException.ThrowIfNullOrEmpty(participant);
        return _host.ChannelBacklog(_endpoint, participant);
    }

    /// <summary>
    /// Sends a message to everyone who is subscribed now, without waiting for any of them. A subscriber who cannot keep up
    /// holds up nobody else: see <see cref="Delivery"/>.
    /// </summary>
    /// <remarks>
    /// On the session's connection the message goes out in the host's next turn, and each subscriber's permission is asked
    /// for again then. On a <see cref="SharedChannel{T}.Link"/> it is handed over before this returns, on the calling
    /// thread, and no permission is asked for: call <see cref="Refresh"/> when one is withdrawn.
    /// </remarks>
    /// <param name="message">The message.</param>
    /// <param name="source">
    /// The participant it comes from, which receivers are told and <see cref="Delivery.Latest"/> merges by. Empty for the
    /// host itself.
    /// </param>
    /// <exception cref="ArgumentException">The message is larger than the channel's own link carries.</exception>
    public void Publish(T message, string source = "") => Send(null, message, source);

    /// <summary>
    /// Sends a message to one participant, as <see cref="Publish"/> does. Nothing happens when they are not subscribed.
    /// </summary>
    /// <param name="participant">The participant.</param>
    /// <param name="message">The message.</param>
    /// <param name="source">The participant it comes from. Empty for the host itself.</param>
    /// <exception cref="ArgumentException">The message is larger than the channel's own link carries.</exception>
    public void SendTo(string participant, T message, string source = "")
    {
        ArgumentException.ThrowIfNullOrEmpty(participant);
        Send(participant, message, source);
    }

    /// <summary>
    /// Asks again who may subscribe, and ends the subscriptions of those who may not: what has not been sent to them is
    /// thrown away. Call it after each withdrawal; <see cref="Host.Refresh"/> and every operation do as well. A participant
    /// permitted again has to subscribe again.
    /// </summary>
    public void Refresh() => _host.RefreshChannel(_endpoint);

    /// <summary>
    /// Closes the channel at once, which ends its subscriptions. Completes when the application's own link is out of use:
    /// every sending end has stopped, also one that was just being opened. A call to the link must not wait for this, since
    /// this waits for the call.
    /// </summary>
    public ValueTask DisposeAsync() => new(_host.CloseChannelAsync(_endpoint));

    private void Send(string? participant, T message, string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _host.SendOnChannel(_endpoint, participant, _codec.Encode(message), source);
    }
}

// An open channel without the type of its messages.
internal sealed class ChannelEndpoint(string name, string target, string declaration, Delivery delivery, int capacity,
    IChannelLink? link, Func<string, bool> canSubscribe, Func<string, bool>? canPublish, Func<string, byte[], bool>? receive)
{
    public readonly string Name = name;
    public readonly string Target = target;
    public readonly string Declaration = declaration;
    public readonly bool Latest = delivery == Delivery.Latest;
    public readonly int Capacity = capacity;
    public readonly IChannelLink? Link = link;
    public readonly Func<string, bool> CanSubscribe = canSubscribe;
    public readonly Func<string, bool>? CanPublish = canPublish;

    // Handles a participant's message. False when it is not in the channel's format.
    public readonly Func<string, byte[], bool>? Receive = receive;

    // Changed under the host's lock. The array is replaced as a whole, so that any thread can read it.
    public volatile HostSubscription[] Subscriptions = [];

    // The one the host is about to add, while the application's own link opens its sending end. One at a time, in a turn.
    public HostSubscription? Opening;

    // What follows is used under the host's lock only.
    private readonly Dictionary<string, long> _skipped = new(StringComparer.Ordinal);
    public readonly List<Task> Stopping = [];
    public bool Closed;

    // A turn that sends what is queued is on its way.
    public bool FlushDue;

    // How many messages for a participant were never sent.
    public long Skipped(string participant) => _skipped.GetValueOrDefault(participant);

    public void Skip(string participant, int messages)
    {
        if (messages > 0) _skipped[participant] = Skipped(participant) + messages;
    }

    public event Action<string>? Subscribed;
    public event Action<string>? Unsubscribed;

    public void RaiseSubscribed(string participant) => Subscribed?.Invoke(participant);

    public void RaiseUnsubscribed(string participant) => Unsubscribed?.Invoke(participant);
}

// One participant's subscription, on the host.
internal sealed class HostSubscription(ChannelEndpoint endpoint, string participant, long number, Link connection)
{
    private readonly ChannelCalls _calls = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IChannelSender? _sender;

    // Published for this subscription and waiting for the host's turn, oldest first. Used under the host's lock only.
    private readonly List<Packet> _queued = [];

    public ChannelEndpoint Endpoint => endpoint;
    public string Participant => participant;
    public long Number => number;
    public Link Connection => connection;
    public bool Ended => _calls.End != ChannelEnd.None;

    // Completes when nothing more leaves on the application's own link.
    public Task Stopped => _stopped.Task;

    // Opens the sending end and returns its offer. No lock is held.
    public byte[] Open(IChannelLink link, Action closed)
    {
        if (!_calls.TryBegin()) return [];
        try
        {
            _sender = link.OpenSender(new ChannelBinding(participant, endpoint.Name, endpoint.Target, number), closed);
            return _sender.Offer.ToArray();
        }
        finally
        {
            Complete();
        }
    }

    // On the application's own link. False when it was not taken. No lock is held.
    public bool Send(byte[] data)
    {
        if (!_calls.TryBegin()) return false;
        try
        {
            return _sender!.Send(data);
        }
        finally
        {
            Complete();
        }
    }

    // False when it had ended before. Nothing is sent from now on, and what waits is thrown away. Under the host's lock.
    public bool Stop(ChannelEnd reason)
    {
        if (!_calls.TryEnd(reason, out bool quiet)) return false;
        int unsent = _queued.Count;
        _queued.Clear();
        connection.Discard(packet =>
        {
            if (packet.Kind != Kind.Message || packet.Id != number) return false;
            unsent++;
            return true;
        });
        endpoint.Skip(participant, unsent);
        if (quiet) ChannelCalls.Stop(_sender, _stopped);
        return true;
    }

    public bool HasQueued => _queued.Count > 0;

    // The messages that wait on the session's connection: for the host's turn, and for the connection. Under the host's
    // lock.
    public int Waiting => _queued.Count + connection.CountMessages(number);

    // Keeps a message until the host's turn. False when too much waits already. Under the host's lock.
    public bool Queue(byte[] data, string source)
    {
        var packet = new Packet(Kind.Message, endpoint.Target, endpoint.Name, source, number, Data: data);
        if (!endpoint.Latest)
        {
            if (Waiting >= endpoint.Capacity) return false;
            _queued.Add(packet);
            return true;
        }
        int earlier = _queued.FindIndex(other => other.Actor == source);
        if (earlier >= 0)
        {
            _queued[earlier] = packet;
            endpoint.Skip(participant, 1);
            return true;
        }
        // Some of these will take the place of what waits for the connection, so that is not counted in yet.
        if (_queued.Count >= endpoint.Capacity) return false;
        _queued.Add(packet);
        return true;
    }

    // Hands what waited for the host's turn to the connection. Returns the message for which there was no room, if any.
    // Under the host's lock.
    public Packet? HandOver()
    {
        Packet? refused = null;
        int taken = 0;
        foreach (var packet in _queued)
        {
            if (!connection.Post(packet, endpoint.Latest, out bool replaced))
            {
                refused = packet;
                break;
            }
            taken++;
            if (replaced)
            {
                endpoint.Skip(participant, 1);
            }
            else if (endpoint.Latest && connection.CountMessages(number) > endpoint.Capacity)
            {
                refused = packet;
                break;
            }
        }
        _queued.RemoveRange(0, taken);
        return refused;
    }

    private void Complete()
    {
        if (_calls.Complete()) ChannelCalls.Stop(_sender, _stopped);
    }
}
