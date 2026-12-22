namespace Fuju.Collaboration;

/// <summary>What gives way when a receiver is slower than the sender.</summary>
public enum Delivery
{
    /// <summary>
    /// Nothing: every message arrives, once and in order. A subscription that cannot keep up ends with
    /// <see cref="ChannelEnd.Behind"/>, so that a gap never goes unnoticed.
    /// </summary>
    Ordered,

    /// <summary>
    /// The past: of the messages that still wait, only the newest of each source is kept. For values such as pointers
    /// and meters, where a message replaces the one before it. A subscription for which too many sources wait ends as an
    /// ordered one does.
    /// </summary>
    Latest,
}

/// <summary>
/// A kind of message the application defines: a name, a format and what gives way when a receiver is slow. Both sides
/// declare the same name, format and <see cref="Delivery"/>, and either both or neither a <see cref="Link"/>. The host
/// refuses whoever declares it otherwise, with <see cref="ChannelEnd.Format"/>. One channel may be open for several targets
/// at once, and each target has its own messages, subscribers and permissions.
/// </summary>
/// <typeparam name="T">The message.</typeparam>
public sealed class SharedChannel<T>
{
    /// <summary>Declares a channel.</summary>
    /// <remarks>
    /// <para>
    /// Two limits hold for what the host sends on the session's connection, and a message that exceeds either ends the
    /// subscription with <see cref="ChannelEnd.Behind"/>. One is <paramref name="capacity"/>, for each subscription by
    /// itself, from the moment a message is published. The other applies to the messages of all channels waiting to go
    /// to one participant. Readings and answers have a separate queue. The channel messages may be as many as the
    /// <c>capacity</c> of the <see cref="Host.Host(string, int, int)"/>, and no more bytes than four messages of the
    /// greatest length the connection takes. A greater <paramref name="capacity"/> makes no more room there.
    /// </para>
    /// <para>
    /// Neither holds on a <paramref name="link"/>, which decides by itself what it takes. What a participant publishes
    /// waits on their own connection, without regard to <paramref name="capacity"/>: see <see cref="Session.Publish{T}"/>.
    /// </para>
    /// </remarks>
    /// <param name="name">The name both sides use.</param>
    /// <param name="codec">How a message becomes bytes; <see cref="Codecs.Bytes"/> for binary data.</param>
    /// <param name="delivery">What gives way when a receiver is slow.</param>
    /// <param name="capacity">
    /// How many messages may wait for one subscription on the session's connection, or with <see cref="Delivery.Latest"/>
    /// from how many sources. The host's declaration counts. Make room for the longest burst: a fast subscriber needs it
    /// too, until the burst is on its way.
    /// </param>
    /// <param name="link">
    /// The application's own way to carry the messages from the host to the subscribers. The session's connection
    /// carries them when it is left out.
    /// </param>
    public SharedChannel(string name, ICodec<T> codec, Delivery delivery = Delivery.Ordered, int capacity = 64,
        IChannelLink? link = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        if (delivery == Delivery.Ordered && link is { IsReliable: false })
            throw new ArgumentException("A link that may lose or reorder messages cannot carry an ordered channel.", nameof(link));
        (Name, Codec, Delivery, Capacity, Link) = (name, codec, delivery, capacity, link);
        Declaration = $"{(delivery == Delivery.Latest ? "latest" : "ordered")}{(link is null ? "" : " link")}:{codec.Format}";
    }

    /// <summary>The name both sides use.</summary>
    public string Name { get; }

    /// <summary>How a message becomes bytes.</summary>
    public ICodec<T> Codec { get; }

    /// <summary>What gives way when a receiver is slow.</summary>
    public Delivery Delivery { get; }

    /// <summary>
    /// How many messages may wait for one subscription, or with <see cref="Delivery.Latest"/> from how many sources.
    /// </summary>
    public int Capacity { get; }

    /// <summary>The application's own way to carry the messages, or null for the session's connection.</summary>
    public IChannelLink? Link { get; }

    // What both sides have to declare alike, sent with every subscription and every message published: how to read the
    // bytes, whether some may be left out, and which way they come. The codec's own name is last, so it cannot pass for
    // the rest.
    internal string Declaration { get; }
}

/// <summary>Why a subscription ended, or could not begin.</summary>
public enum ChannelEnd
{
    /// <summary>It has not ended.</summary>
    None,

    /// <summary>The subscriber left.</summary>
    Left,

    /// <summary>
    /// The host does not permit it, or no longer does. A target that does not exist gives the same answer.
    /// </summary>
    Denied,

    /// <summary>
    /// The two sides declare the channel differently: its format, its <see cref="Delivery"/>, or whether it has a link of
    /// its own. Also when a message is not what the format promises.
    /// </summary>
    Format,

    /// <summary>
    /// The participant is subscribed to the target already, and that subscription goes on. One is enough: the application
    /// passes its messages on to every window that shows them.
    /// </summary>
    Duplicate,

    /// <summary>The host closed the channel.</summary>
    Closed,

    /// <summary>
    /// A message could not be sent: the subscriber did not keep up, or the message is larger than their connection
    /// carries, which the host reports with <see cref="Host.Faulted"/>.
    /// </summary>
    Behind,

    /// <summary>The connection was lost or replaced.</summary>
    Disconnected,

    /// <summary>The application's own link closed.</summary>
    Link,
}

/// <summary>A subscription could not begin.</summary>
public sealed class ChannelException : Exception
{
    internal ChannelException(ChannelEnd reason) : base(Describe(reason)) => Reason = reason;

    /// <summary>Why it could not begin.</summary>
    public ChannelEnd Reason { get; }

    private static string Describe(ChannelEnd reason) => reason switch
    {
        ChannelEnd.Denied => "The host does not permit this subscription.",
        ChannelEnd.Format => "The host declares this channel differently: its format, its delivery, or whether it has a link of its own.",
        ChannelEnd.Duplicate => "The participant is subscribed to this target already.",
        ChannelEnd.Closed => "The host closed the channel.",
        ChannelEnd.Disconnected => "The session is not connected.",
        ChannelEnd.Link => "The channel's own link closed.",
        ChannelEnd.Behind => "Too much waits on the connection.",
        _ => "The subscription ended before it began.",
    };
}
