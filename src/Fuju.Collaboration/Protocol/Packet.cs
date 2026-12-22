namespace Fuju.Collaboration;

/// <summary>
/// What a <see cref="Packet"/> says. The numbers travel: a change to them needs a new version in
/// <see cref="PacketFormat"/>.
/// </summary>
internal enum Kind
{
    Join,
    Welcome,
    Ready,
    Denied,
    Invoke,
    Inspect,
    Reply,
    Record,
    Reading,
    Removed,
    Watch,
    Unwatch,
    Subscribe,
    Subscribed,
    Unsubscribe,
    Message,
    Revoked,
    Publish,
}

/// <summary>
/// One message between a host and a session. A packet waits in a <see cref="Link"/> without being copied, so its data
/// must not change once it has been posted.
/// </summary>
/// <remarks>
/// For a reading or its removal, Id identifies the watch and Version identifies the value.
/// For an operation record, Id belongs to the actor's request and Version identifies the recipient's watch.
/// Watch zero means the session reads all permitted targets.
/// </remarks>
internal sealed record Packet(
    Kind Kind,
    string Target = "",
    string Name = "",
    string Actor = "",
    long Id = 0,
    long Version = 0,
    long Order = 0,
    Outcome Outcome = Outcome.Unknown,
    string? Detail = null,
    byte[]? Data = null)
{
    /// <summary>
    /// What the packet was made from, so that whoever posted it can tell what it is about while it waits. It does not
    /// travel.
    /// </summary>
    public object? Source { get; init; }
}
