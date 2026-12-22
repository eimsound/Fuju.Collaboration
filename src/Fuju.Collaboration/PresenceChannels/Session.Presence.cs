namespace Fuju.Collaboration;

public sealed partial class Session
{
    /// <summary>
    /// Shares the presence of the person at this device with the other participants, and shows theirs in
    /// <paramref name="people"/>, as far as the host passes it on. Windows can follow the others from then on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It lasts until the subscription ends: when it is disposed, when the host withdraws the permission or stops sharing,
    /// and when the connection is lost. The others then stay in <paramref name="people"/>, marked as not connected and
    /// without pointers, selections and views, and those the host does not permit to be seen any more go. Call this again
    /// after <see cref="ReconnectAsync"/>, with the same <paramref name="people"/>. Calling it again on a live session
    /// replaces that session's previous presence subscription.
    /// </para>
    /// <para>
    /// <paramref name="people"/> changes where the session raises its events, so it belongs there: in an application with
    /// windows, on the UI thread, which the session was joined on.
    /// </para>
    /// </remarks>
    /// <param name="people">
    /// The participants as this device shows them. The person at the device has the identifier <see cref="Participant"/>.
    /// The name others see is the one the host gives them.
    /// </param>
    /// <param name="cancellationToken">Gives up waiting for the host's answer.</param>
    /// <returns>The subscription, once the host has permitted it.</returns>
    /// <exception cref="ArgumentException">The person at the device has another identifier.</exception>
    /// <exception cref="ChannelException">The host does not share presence with this participant, or the session is not
    /// connected.</exception>
    public Task<ChannelSubscription> SharePresenceAsync(Participants people, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(people);
        if (people.Local?.Id != Participant)
            throw new ArgumentException($"The host knows the person at this device as '{Participant}'. Give Participants that identifier.", nameof(people));
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<ChannelSubscription>(cancellationToken);

        // The host accepts one subscription per target. Leave first on the same ordered connection, even when the
        // application still holds the old subscription. Leave may notify the application, so call it outside the lock.
        ChannelSubscription? previous;
        lock (_gate)
            previous = _subscriptions.Values.FirstOrDefault(static s =>
                s.Channel == PresenceChannel.Shared.Name && s.Target == PresenceChannel.Everybody);
        if (previous is not null)
            Leave(previous, ChannelEnd.Left);
        return SharePresenceAsync(people, people.ConnectToHost(), cancellationToken);
    }

    private async Task<ChannelSubscription> SharePresenceAsync(Participants people, PresenceLink link, CancellationToken cancellationToken)
    {
        ChannelSubscription subscription;
        try
        {
            subscription = await SubscribeAsync(PresenceChannel.Shared, PresenceChannel.Everybody,
                update => { link.Receive(update); }, cancellationToken);
        }
        catch (Exception exception)
        {
            Tell(() => End((exception as ChannelException)?.Reason ?? ChannelEnd.Left));
            throw;
        }

        // Nothing is said before the host has answered: until then it takes what arrives for the subscription before this one.
        Tell(() =>
        {
            subscription.Ended += () => End(subscription.End);
            link.Ready += Send;
            Send();
        });
        return subscription;

        void Send() => PresenceChannel.Drain(link, update =>
        {
            // An update is handed out once. Without one the host would go on showing what is over, so it is told to stop.
            if (!Publish(PresenceChannel.Shared, PresenceChannel.Own[(int)update.Part], update))
                Leave(subscription, ChannelEnd.Behind);
        });

        void End(ChannelEnd reason)
        {
            link.Dispose();
            if (reason != ChannelEnd.Denied)
                return;
            foreach (Participant participant in people.All.ToArray())
            {
                if (participant.IsIntroduced)
                    people.Remove(participant);
            }
        }
    }
}
