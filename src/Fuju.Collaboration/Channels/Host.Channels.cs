namespace Fuju.Collaboration;

// The shared channels. What a participant asks for arrives under the lock. The application's functions run in turns, and
// its own link is called with no lock held.
public sealed partial class Host
{
    private readonly Dictionary<ChannelKey, ChannelEndpoint> _channels = [];

    // The newest subscription each connected participant asked for.
    private readonly Dictionary<string, long> _lastSubscriptions = new(StringComparer.Ordinal);

    /// <summary>
    /// Opens a channel for one target. Nobody receives or sends anything on it unless the application permits it here, and
    /// what counts is the permission as it stands: for a subscription when it begins, whenever messages leave on the
    /// session's connection, and with every <see cref="Refresh()"/>; for a participant's message when it arrives.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="target">
    /// The target, such as the identifier of one playback. Something new needs a new identifier, so that a message still on
    /// its way to what was closed cannot reach it.
    /// </param>
    /// <param name="canSubscribe">Whether a participant may receive this target's messages.</param>
    /// <param name="canPublish">Whether a participant may send to the host. Nobody may when it is left out.</param>
    /// <param name="received">Handles a participant's message: who sent it, and the message.</param>
    /// <exception cref="InvalidOperationException">The channel is open for this target already.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public HostChannel<T> Open<T>(SharedChannel<T> channel, string target, Func<string, bool> canSubscribe,
        Func<string, bool>? canPublish = null, Action<string, T>? received = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(canSubscribe);
        if (canPublish is not null) ArgumentNullException.ThrowIfNull(received);
        var codec = channel.Codec;
        Func<string, byte[], bool>? receive = received is null ? null : (participant, data) =>
        {
            T message;
            try
            {
                message = codec.Decode(data);
            }
            catch (Exception)
            {
                return false; // Not what the format promises. The sender is told, and nobody else notices.
            }
            received(participant, message);
            return true;
        };
        var endpoint = new ChannelEndpoint(channel.Name, target, channel.Declaration, channel.Delivery, channel.Capacity,
            channel.Link, canSubscribe, canPublish, receive);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_channels.TryAdd(new ChannelKey(channel.Name, target), endpoint))
                throw new InvalidOperationException($"The channel '{channel.Name}' is open for '{target}' already.");
        }
        return new HostChannel<T>(this, endpoint, codec);
    }

    // To one participant or, without one, to every subscriber: those there are now, and nobody who comes later. From any
    // thread.
    internal void SendOnChannel(ChannelEndpoint endpoint, string? participant, byte[] data, string source)
    {
        if (endpoint.Link is not { } link)
        {
            QueueOnChannel(endpoint, participant, data, source);
            return;
        }
        if (data.Length > link.MaxMessageBytes)
            throw new ArgumentException($"The message has {data.Length} bytes, and the channel's link carries {link.MaxMessageBytes}.");
        foreach (var subscription in endpoint.Subscriptions)
            if (participant is null || subscription.Participant == participant)
                SendOnLink(subscription, data);
    }

    // Each subscription keeps what is for it until the host's next turn, up to its limit. One turn takes everything that
    // waits, however much is published before it comes.
    private void QueueOnChannel(ChannelEndpoint endpoint, string? participant, byte[] data, string source)
    {
        lock (_gate)
        {
            bool queued = false;
            foreach (var subscription in endpoint.Subscriptions)
            {
                if (participant is not null && subscription.Participant != participant) continue;
                if (subscription.Queue(data, source))
                {
                    queued = true;
                    continue;
                }
                endpoint.Skip(subscription.Participant, 1);
                EndSubscription(subscription, ChannelEnd.Behind);
            }
            if (!queued || endpoint.FlushDue) return;
            endpoint.FlushDue = true;
        }
        Enter(() => FlushChannel(endpoint));
    }

    // In a turn: what waits goes to the connections of those who are permitted now.
    private void FlushChannel(ChannelEndpoint endpoint)
    {
        HostSubscription[] waiting;
        lock (_gate)
        {
            endpoint.FlushDue = false;
            waiting = Array.FindAll(endpoint.Subscriptions, static subscription => subscription.HasQueued);
        }
        foreach (var subscription in waiting)
        {
            if (!Permits(endpoint.CanSubscribe, subscription.Participant))
            {
                EndSubscription(subscription, ChannelEnd.Denied);
                continue;
            }
            Packet? refused;
            bool tooLong;
            lock (_gate)
            {
                // Nothing is left of what waited if it ended while the application was asked.
                refused = subscription.HandOver();
                if (refused is null) continue;
                tooLong = _members.GetValueOrDefault(subscription.Participant)?.Line is { } line
                    && PacketFormat.Measure(refused) > line.MaxMessageBytes;
                EndSubscription(subscription, ChannelEnd.Behind);
            }
            if (tooLong)
                Report(new InvalidOperationException($"A message of {refused.Data!.Length} bytes on the channel " +
                    $"'{endpoint.Name}' is longer than the connection to '{subscription.Participant}' carries."));
        }
    }

    private void SendOnLink(HostSubscription subscription, byte[] data)
    {
        var endpoint = subscription.Endpoint;
        // What may be skipped is the link's to decide. In an ordered channel a gap is the end.
        var failure = endpoint.Latest ? ChannelEnd.None : ChannelEnd.Behind;
        try
        {
            if (subscription.Send(data)) return;
        }
        catch (Exception exception)
        {
            failure = ChannelEnd.Link;
            Enter(() => Report(exception));
        }
        lock (_gate) endpoint.Skip(subscription.Participant, 1);
        if (failure != ChannelEnd.None) EndSubscription(subscription, failure);
    }

    internal (int Waiting, long Skipped) ChannelBacklog(ChannelEndpoint endpoint, string participant)
    {
        lock (_gate)
        {
            var subscription = Array.Find(endpoint.Subscriptions, other => other.Participant == participant);
            return (subscription?.Waiting ?? 0, endpoint.Skipped(participant));
        }
    }

    internal void RefreshChannel(ChannelEndpoint endpoint) => Enter(() => AskSubscribers(endpoint));

    internal Task CloseChannelAsync(ChannelEndpoint endpoint)
    {
        lock (_gate)
        {
            if (!endpoint.Closed)
            {
                endpoint.Closed = true;
                _channels.Remove(new ChannelKey(endpoint.Name, endpoint.Target));
            }
            if (endpoint.Opening is { } opening) EndSubscription(opening, ChannelEnd.Closed);
            foreach (var subscription in endpoint.Subscriptions) EndSubscription(subscription, ChannelEnd.Closed);
            return Task.WhenAll(endpoint.Stopping);
        }
    }

    partial void ChannelReceived(string participant, Packet packet)
    {
        if (FindLink(participant) is not { } connection) return;
        if (packet.Kind == Kind.Subscribe)
        {
            // A number is used once, so that nothing of an old subscription can pass for a new one.
            if (packet.Id <= _lastSubscriptions.GetValueOrDefault(participant)) return;
            _lastSubscriptions[participant] = packet.Id;
        }
        Enter(() => HandleChannel(participant, connection, packet));
    }

    partial void ChannelsLost(string participant)
    {
        _lastSubscriptions.Remove(participant);
        foreach (var endpoint in _channels.Values)
            foreach (var subscription in endpoint.Subscriptions)
                if (subscription.Participant == participant) EndSubscription(subscription, ChannelEnd.Disconnected);
    }

    // In a turn, without the lock: when it returns, whoever may no longer subscribe is sent nothing more.
    partial void RefreshChannels()
    {
        ChannelEndpoint[] open;
        lock (_gate) open = [.. _channels.Values];
        foreach (var endpoint in open) AskSubscribers(endpoint);
    }

    // In a turn, without the lock.
    private void AskSubscribers(ChannelEndpoint endpoint)
    {
        foreach (var subscription in endpoint.Subscriptions)
            if (!Permits(endpoint.CanSubscribe, subscription.Participant)) EndSubscription(subscription, ChannelEnd.Denied);
    }

    // In a turn, for one message of a participant.
    private void HandleChannel(string participant, Link connection, Packet packet)
    {
        ChannelEndpoint? endpoint;
        lock (_gate)
        {
            // The connection may have ended while the message waited for its turn.
            if (FindLink(participant) != connection) return;
            _channels.TryGetValue(new ChannelKey(packet.Name, packet.Target), out endpoint);
        }
        switch (packet.Kind)
        {
            case Kind.Subscribe:
                Subscribe(participant, connection, endpoint, packet);
                break;
            case Kind.Unsubscribe:
                if (endpoint is null) break;
                foreach (var subscription in endpoint.Subscriptions)
                    if (subscription.Participant == participant && subscription.Number == packet.Id)
                        EndSubscription(subscription, ChannelEnd.Left);
                break;
            case Kind.Publish:
                if (endpoint is { CanPublish: { } canPublish, Receive: { } receive } && packet.Detail == endpoint.Declaration
                    && Permits(canPublish, participant) && receive(participant, packet.Data ?? []))
                    break;
                // Each numbered message has an answer of its own. One without a number may have been replaced by a newer
                // one on its way here, and its answer may be on the way back.
                PostOrClose(connection, new Packet(Kind.Publish, packet.Target, packet.Name, Id: packet.Id,
                    Outcome: Outcome.Rejected), latest: packet.Id == 0);
                break;
        }
    }

    private void Subscribe(string participant, Link connection, ChannelEndpoint? endpoint, Packet request)
    {
        // Whether a target exists is not everyone's to know: without it the answer is the same as without permission.
        if (endpoint is null || !Permits(endpoint.CanSubscribe, participant))
        {
            PostOrClose(connection, Revoked(request.Target, request.Name, request.Id, ChannelEnd.Denied));
            return;
        }
        if (request.Detail != endpoint.Declaration)
        {
            PostOrClose(connection, Revoked(request.Target, request.Name, request.Id, ChannelEnd.Format));
            return;
        }
        var subscription = new HostSubscription(endpoint, participant, request.Id, connection);
        lock (_gate)
        {
            var refusal = endpoint.Closed ? ChannelEnd.Closed
                : Array.Exists(endpoint.Subscriptions, other => other.Participant == participant) ? ChannelEnd.Duplicate
                : ChannelEnd.None;
            if (refusal != ChannelEnd.None)
            {
                PostOrClose(connection, Revoked(request.Target, request.Name, request.Id, refusal));
                return;
            }
            // From here on, closing the channel ends this one too, and waits for its link.
            endpoint.Opening = subscription;
        }
        byte[]? offer = null;
        if (endpoint.Link is { } link)
        {
            try
            {
                offer = subscription.Open(link, () => EndSubscription(subscription, ChannelEnd.Link));
            }
            catch (Exception exception)
            {
                Report(exception);
                EndSubscription(subscription, ChannelEnd.Link);
            }
        }
        lock (_gate)
        {
            endpoint.Opening = null;
            // The connection may have ended while the application was asked.
            if (FindLink(participant) != connection) EndSubscription(subscription, ChannelEnd.Disconnected);
            if (subscription.Ended) return;
            endpoint.Subscriptions = [.. endpoint.Subscriptions, subscription];
            // First of all, so that the subscriber knows the number before anything is sent to it.
            PostOrClose(connection, new Packet(Kind.Subscribed, endpoint.Target, endpoint.Name, Id: request.Id, Data: offer));
        }
        endpoint.RaiseSubscribed(participant);
    }

    // Ends a subscription once. From any thread, also under the lock.
    private void EndSubscription(HostSubscription subscription, ChannelEnd reason)
    {
        var endpoint = subscription.Endpoint;
        bool begun;
        lock (_gate)
        {
            if (!subscription.Stop(reason)) return;
            begun = Array.IndexOf(endpoint.Subscriptions, subscription) >= 0;
            if (begun) endpoint.Subscriptions = Array.FindAll(endpoint.Subscriptions, other => other != subscription);
            endpoint.Stopping.RemoveAll(static stopped => stopped.IsCompleted);
            if (!subscription.Stopped.IsCompletedSuccessfully) endpoint.Stopping.Add(WhenStoppedAsync(subscription));
            // Its unsent messages are gone, which leaves room to say so.
            if (reason is not (ChannelEnd.Left or ChannelEnd.Disconnected))
                PostOrClose(subscription.Connection,
                    Revoked(endpoint.Target, endpoint.Name, subscription.Number, reason));
        }
        if (begun) Enter(() => endpoint.RaiseUnsubscribed(subscription.Participant));
    }

    private async Task WhenStoppedAsync(HostSubscription subscription)
    {
        try
        {
            await subscription.Stopped.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Enter(() => Report(exception));
        }
    }

    // An answer the participant waits for. When there is no room for it they are behind on everything, and are better told
    // by the end of the connection than not at all.
    private static void PostOrClose(Link connection, Packet packet, bool latest = false)
    {
        if (!connection.Post(packet, latest)) connection.Close();
    }

    private static Packet Revoked(string target, string name, long number, ChannelEnd reason) =>
        new(Kind.Revoked, target, name, Id: number, Version: (long)reason);

    private readonly struct ChannelKey(string name, string target) : IEquatable<ChannelKey>
    {
        private readonly string _name = name, _target = target;

        public bool Equals(ChannelKey other) => _name == other._name && _target == other._target;

        public override bool Equals(object? obj) => obj is ChannelKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_name, _target);
    }
}
