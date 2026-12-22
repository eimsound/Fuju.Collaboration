namespace Fuju.Collaboration;

/// <summary>
/// The channel that carries presence between a host and its participants. Of what still waits to be sent only the newest
/// counts, for each participant and part by itself: a link hands out every change once, so no part may take another's place.
/// How much of that may wait is left to the connection, which has a limit of its own.
/// </summary>
internal static class PresenceChannel
{
    internal static readonly SharedChannel<PresenceUpdate> Shared =
        new("fuju.presence", new PresenceCodec(), Delivery.Latest, capacity: int.MaxValue);

    /// <summary>Where the host tells each participant of the others. The source of a message says what it replaces.</summary>
    internal const string Everybody = "everybody";

    /// <summary>
    /// Where a participant tells the host of their own presence, by <see cref="PresencePart"/>. What they publish replaces
    /// what waits for the same target, so every part has one.
    /// </summary>
    internal static readonly string[] Own = ["participant", "pointer", "selection", "view"];

    /// <summary>
    /// Sends everything the link has for its other end. The links are told of a change inside whatever made it, which may
    /// be an effect of the application's: that one does not come to depend on what is read here.
    /// </summary>
    internal static void Drain(PresenceLink link, Action<PresenceUpdate> send) => _ = Reactive.Untracked(() =>
    {
        while (link.TryTake(out PresenceUpdate update))
            send(update);
        return true;
    });
}
