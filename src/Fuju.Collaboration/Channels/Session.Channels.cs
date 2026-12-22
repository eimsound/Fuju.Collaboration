namespace Fuju.Collaboration;

public sealed partial class Session
{
    // The subscriptions the host was asked for and that have not ended, by number. Guarded by the lock.
    private readonly Dictionary<long, ChannelSubscription> _subscriptions = [];
    private long _lastSubscription, _lastMessage;

    /// <summary>
    /// Raised for a message published here that the host did not take, because the participant may not publish there, the
    /// target does not exist, or the two sides declare the channel differently. The arguments are the channel's name and
    /// the target. Raised once for each message of a <see cref="Delivery.Ordered"/> channel.
    /// </summary>
    public event Action<string, string>? PublishDenied;

    /// <summary>
    /// Subscribes to a channel's target. What the host sends from now on goes to <paramref name="received"/>, where the
    /// session raises its events, or on the link's own thread for a channel with a <see cref="SharedChannel{T}.Link"/>.
    /// After a reconnection, subscribe again.
    /// </summary>
    /// <remarks>
    /// A participant has one subscription to a target at a time. While it is active the host refuses another with
    /// <see cref="ChannelEnd.Duplicate"/>, so windows that show the same target share one.
    /// </remarks>
    /// <param name="channel">The channel, declared as the host declares it.</param>
    /// <param name="target">The target.</param>
    /// <param name="received">Handles one message. It may be called before the returned task completes.</param>
    /// <param name="cancellationToken">Gives up waiting for the host's answer, and the subscription with it.</param>
    /// <returns>The subscription, once the host has permitted it.</returns>
    /// <exception cref="ChannelException">The host does not permit it, or the session is not connected.</exception>
    public Task<ChannelSubscription> SubscribeAsync<T>(SharedChannel<T> channel, string target, Action<T> received,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(received);
        return SubscribeAsync(channel, target, (_, message) => received(message), cancellationToken);
    }

    /// <summary>
    /// Subscribes to a channel's target, with the source the host gave each message: the participant it came from, or an
    /// empty string for the host's own. Messages on a <see cref="SharedChannel{T}.Link"/> have no source.
    /// </summary>
    /// <inheritdoc cref="SubscribeAsync{T}(SharedChannel{T}, string, Action{T}, CancellationToken)"/>
    public Task<ChannelSubscription> SubscribeAsync<T>(SharedChannel<T> channel, string target,
        Action<string, T> received, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(received);
        var codec = channel.Codec;
        return SubscribeAsync(channel.Name, target, channel.Declaration, channel.Link, (source, data) =>
        {
            T message;
            try
            {
                message = codec.Decode(data.Span);
            }
            catch (Exception)
            {
                return false; // Not what the format promises: the subscription ends and says so.
            }
            received(source, message);
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Sends a message to the host, which takes it if this participant may publish there and otherwise answers with
    /// <see cref="PublishDenied"/>. It always travels on the session's connection.
    /// </summary>
    /// <param name="channel">The channel, declared as the host declares it.</param>
    /// <param name="target">The target.</param>
    /// <param name="message">The message.</param>
    /// <returns>
    /// False if the session is disconnected, the message is too large or the outgoing channel queue is full.
    /// All channels on the connection share this queue. It holds up to four times the maximum message size in bytes.
    /// The message count is also limited to 256, or 4352 in a session that reads on demand. Operations queue separately.
    /// </returns>
    public bool Publish<T>(SharedChannel<T> channel, string target, T message)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrEmpty(target);
        byte[] data = channel.Codec.Encode(message);
        bool latest = channel.Delivery == Delivery.Latest;
        lock (_gate)
        {
            // Without a number a message may take the place of the one before it, and so may the host's answers.
            long number = latest ? 0 : ++_lastMessage;
            return ActiveLink is { } link && link.Post(
                new Packet(Kind.Publish, target, channel.Name, Id: number, Detail: channel.Declaration, Data: data), latest);
        }
    }

    private async Task<ChannelSubscription> SubscribeAsync(string channel, string target, string declaration,
        IChannelLink? link, Func<string, ReadOnlyMemory<byte>, bool> handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ChannelSubscription subscription;
        lock (_gate)
        {
            if (ActiveLink is not { } active) throw new ChannelException(ChannelEnd.Disconnected);
            subscription = new ChannelSubscription(this, channel, target, ++_lastSubscription, link, handle);
            if (!active.Post(new Packet(Kind.Subscribe, target, channel, Id: subscription.Number, Detail: declaration)))
                throw new ChannelException(ChannelEnd.Behind);
            _subscriptions.Add(subscription.Number, subscription);
        }
        using (cancellationToken.UnsafeRegister(_ => Leave(subscription, ChannelEnd.Left), null))
        {
            try
            {
                await subscription.Opened.ConfigureAwait(false);
            }
            catch (ChannelException) when (subscription.End == ChannelEnd.Left)
            {
                // Given up. Nobody else has the subscription yet.
            }
        }
        if (subscription.End == ChannelEnd.Left) throw new OperationCanceledException(cancellationToken);
        return subscription;
    }

    // Ends a subscription from this side. From any thread.
    internal void Leave(ChannelSubscription subscription, ChannelEnd reason)
    {
        lock (_gate)
        {
            if (!_subscriptions.Remove(subscription.Number)) return;
            End(subscription, reason);
            // Without room to say so the host would go on sending, so the connection is of no more use.
            var notice = new Packet(Kind.Unsubscribe, subscription.Target, subscription.Channel, Id: subscription.Number);
            if (ActiveLink is { } link && !link.Post(notice)) link.Close();
        }
        Notify();
    }

    // Tells the application something in its turn. From any thread.
    internal void Tell(Action notice)
    {
        lock (_gate) _notices.Enqueue(notice);
        Notify();
    }

    // Under the lock. Whoever releases it calls Notify or Drain.
    private void End(ChannelSubscription subscription, ChannelEnd reason)
    {
        if (subscription.Stop(reason)) _notices.Enqueue(subscription.Announce);
    }

    partial void ChannelReceived(Packet packet)
    {
        if (packet.Kind == Kind.Publish)
        {
            _notices.Enqueue(() => PublishDenied?.Invoke(packet.Name, packet.Target));
            return;
        }
        // Whatever was on its way when a subscription ended here is void.
        if (!_subscriptions.TryGetValue(packet.Id, out var subscription)) return;
        switch (packet.Kind)
        {
            case Kind.Subscribed:
                _notices.Enqueue(() => subscription.Open(packet.Data));
                break;
            case Kind.Message:
                _notices.Enqueue(() => subscription.Receive(packet.Actor, packet.Data));
                break;
            case Kind.Revoked:
                _subscriptions.Remove(packet.Id);
                End(subscription, packet.Version is > (long)ChannelEnd.None and <= (long)ChannelEnd.Link
                    ? (ChannelEnd)packet.Version : ChannelEnd.Denied);
                break;
        }
    }

    partial void ChannelsLost()
    {
        foreach (var subscription in _subscriptions.Values) End(subscription, ChannelEnd.Disconnected);
        _subscriptions.Clear();
    }
}
