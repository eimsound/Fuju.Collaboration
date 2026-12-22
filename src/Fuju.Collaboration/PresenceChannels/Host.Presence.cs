namespace Fuju.Collaboration;

public sealed partial class Host
{
    /// <summary>
    /// Shows the participants to each other: who is here, their pointers, selections and views, and who follows whom. A
    /// participant takes part once their application calls <see cref="Session.SharePresenceAsync(Participants, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each participant is told only what the <c>canSee</c> function of <paramref name="people"/> lets them see, and is
    /// believed only about themselves. Someone whose connection is lost stays in <paramref name="people"/>, marked as not
    /// connected.
    /// </para>
    /// <para>
    /// On a slow connection the newest state takes the place of the one that waits, so up to four messages wait for a
    /// participant about each other one. The host's <c>capacity</c> has to have room for them.
    /// </para>
    /// <para>
    /// <paramref name="people"/> changes where the host's functions run, so it belongs there: for a host created on the UI
    /// thread, on that thread. On a host without a <see cref="SynchronizationContext"/>, use it only in the host's functions
    /// and events, which run one at a time.
    /// </para>
    /// </remarks>
    /// <param name="people">
    /// Everybody here, with the person at the host if there is one. Participants are added to it as they come.
    /// </param>
    /// <param name="nameOf">
    /// The name others see for a participant, or <see langword="null"/> for one who may not take part. Call
    /// <see cref="HostPresence.Refresh"/> when an answer changes.
    /// </param>
    /// <returns>The sharing, which ends when it is disposed.</returns>
    /// <exception cref="InvalidOperationException">The host shares presence already.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public HostPresence SharePresence(Participants people, Func<string, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(nameOf);
        lock (_gate) // Nobody can subscribe before the sharing listens.
            return new HostPresence(this, people, nameOf);
    }

    // Where the host's functions run, or here once the host is disposed: then none of them runs any more.
    internal void RunInTurn(Action action)
    {
        bool over;
        lock (_gate)
            over = _disposed;
        if (over)
            action();
        else
            Enter(action);
    }
}
