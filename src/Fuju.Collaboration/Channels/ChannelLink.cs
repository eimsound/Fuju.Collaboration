namespace Fuju.Collaboration;

/// <summary>
/// An application's own way to carry a channel's messages from the host to its subscribers, such as a real-time link
/// for sound. The session's connection still decides who subscribes and says when a subscription ends. Encryption, and
/// tying the link's connection to the participant the binding names, are the application's: a subscription's number is
/// not a secret, so send one in <see cref="IChannelSender.Offer"/>.
/// </summary>
public interface IChannelLink
{
    /// <summary>Whether every message arrives, once and in order.</summary>
    bool IsReliable { get; }

    /// <summary>The largest encoded message the link carries, in bytes.</summary>
    int MaxMessageBytes { get; }

    /// <summary>
    /// Opens the sending end of one subscription, on the host. Called where the host calls the application's other
    /// functions, and must not wait. An exception is reported by <see cref="Host.Faulted"/> and refuses the subscription.
    /// </summary>
    /// <param name="binding">The subscription the end belongs to, and no other.</param>
    /// <param name="closed">
    /// Ends the subscription when the link fails. May be called from any thread; does nothing once the subscription ended.
    /// </param>
    IChannelSender OpenSender(ChannelBinding binding, Action closed);

    /// <summary>
    /// Opens the receiving end of one subscription, at the participant's side. Called where the session raises its events,
    /// and must not wait. Whoever subscribed gets its exception. When the subscription ends, for any reason, the end is
    /// disposed once, on a thread of its own, after the last message being handled is finished.
    /// </summary>
    /// <param name="binding">The subscription the end belongs to, and no other.</param>
    /// <param name="offer">What the sending end offered.</param>
    /// <param name="received">
    /// Hands over one message, from any thread. The bytes are read before it returns. Does nothing once the subscription
    /// ended.
    /// </param>
    /// <param name="closed">
    /// Ends the subscription when the link fails. May be called from any thread; does nothing once the subscription ended.
    /// </param>
    IAsyncDisposable OpenReceiver(ChannelBinding binding, ReadOnlyMemory<byte> offer,
        Action<ReadOnlyMemory<byte>> received, Action closed);
}

/// <summary>
/// The sending end of one subscription. When the subscription ends, for any reason, it is disposed once, on a thread of
/// its own, after the last send being made has returned. Disposing throws away what it has not sent, and completes when
/// nothing more leaves the host: until then the application can show that it is stopping.
/// </summary>
public interface IChannelSender : IAsyncDisposable
{
    /// <summary>
    /// What the receiving end needs to find and prove this subscription, such as an address and a fresh secret. The
    /// session's connection carries it to the subscriber alone.
    /// </summary>
    ReadOnlyMemory<byte> Offer { get; }

    /// <summary>
    /// Sends one message or drops it, without waiting. Called on the thread that publishes, with no lock of the library
    /// held, so calls overlap when the application publishes from several threads at once. The bytes stay as they are and
    /// may be kept.
    /// </summary>
    /// <returns>
    /// Whether the message was taken. In a <see cref="Delivery.Ordered"/> channel a message that is not taken ends the
    /// subscription, and so does an exception in any channel.
    /// </returns>
    bool Send(ReadOnlyMemory<byte> message);
}

/// <summary>The one subscription an end of an application's own link belongs to.</summary>
public sealed class ChannelBinding
{
    internal ChannelBinding(string participant, string channel, string target, long number) =>
        (Participant, Channel, Target, Number) = (participant, channel, target, number);

    /// <summary>The participant who subscribed, as the host knows them.</summary>
    public string Participant { get; }

    /// <summary>The channel's name.</summary>
    public string Channel { get; }

    /// <summary>The target.</summary>
    public string Target { get; }

    /// <summary>The subscription's number. The participant's session never uses it again.</summary>
    public long Number { get; }
}
