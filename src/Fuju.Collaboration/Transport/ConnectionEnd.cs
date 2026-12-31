namespace Fuju.Collaboration;

/// <summary>
/// Why a connection ended, as this side knows it: <see cref="Session.ConnectionEnd"/> and
/// <see cref="Host.ConnectionEndOf"/>. The other side may know more, and call it something else.
/// </summary>
public enum ConnectionEnd
{
    /// <summary>It has not ended, or there has been none.</summary>
    None,

    /// <summary>This side gave it up: the session was disposed, or the attempt to join was cancelled.</summary>
    Left,

    /// <summary>The other side closed it, without having said why.</summary>
    Closed,

    /// <summary>The transport failed: the network was lost, or the other side ended without closing the connection.</summary>
    Broken,

    /// <summary>
    /// The other side sent something that is no message of this library's, or one that has no place where it came. The two
    /// were built with versions that do not go together, or the other side does not keep to the rules.
    /// </summary>
    BadMessage,

    /// <summary>
    /// This side could not go on: code threw while it dealt with a message, or something that has to be sent is longer than
    /// the connection carries.
    /// </summary>
    Failed,

    /// <summary>The participant was too far behind for the host to keep every record for them.</summary>
    Behind,

    /// <summary>The participation went on over a newer connection.</summary>
    Replaced,

    /// <summary>The participation is over: the host refused it, or has forgotten it.</summary>
    Ended,
}
