namespace Fuju.Collaboration;

/// <summary>Which part of a participant's presence a <see cref="PresenceUpdate"/> carries.</summary>
public enum PresencePart : byte
{
    /// <summary>Who they are, whether they are connected, and whom they follow.</summary>
    Participant,

    /// <summary>The pointer and the control in use.</summary>
    Pointer,

    /// <summary>The selection.</summary>
    Selection,

    /// <summary>The view, for a recipient who follows them.</summary>
    View,
}

/// <summary>
/// What a <see cref="PresenceLink"/> has for its other end: one part of one participant's presence, whole, as the recipient
/// may know it. A newer update of the same <see cref="Participant"/> and <see cref="Part"/> replaces an older one, which
/// need not be sent any more, even if that said they had left.
/// </summary>
/// <remarks>Only the properties of its part are set. A codec writes those and leaves the others at their defaults.</remarks>
public readonly struct PresenceUpdate
{
    /// <summary>
    /// Whom it is about. Empty in the update that says that every participant has been named since the link began, so that
    /// those who left in the meantime can go.
    /// </summary>
    public string Participant { get; init; }

    /// <summary>The part it carries.</summary>
    public PresencePart Part { get; init; }

    /// <summary>Counts the updates of the link it was taken from. The other end ignores one that is older than what it has.</summary>
    public long Version { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: the name.</summary>
    public string? Name { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: whether it is an AI agent.</summary>
    public bool IsAgent { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: whether the connection to them is up.</summary>
    public bool IsConnected { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: whether they are gone for good. Nothing else is set then.</summary>
    public bool HasLeft { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: the application's own word on what they are doing.</summary>
    public string? Status { get; init; }

    /// <summary>With <see cref="PresencePart.Participant"/>: the identifiers of those they follow.</summary>
    public IReadOnlyList<string>? Following { get; init; }

    /// <summary>With <see cref="PresencePart.Pointer"/>: the pointer.</summary>
    public Place? Pointer { get; init; }

    /// <summary>With <see cref="PresencePart.Pointer"/>: the control in use.</summary>
    public Place? Active { get; init; }

    /// <summary>With <see cref="PresencePart.Selection"/>: the selection.</summary>
    public IReadOnlyList<SharedSelection>? Selection { get; init; }

    /// <summary>With <see cref="PresencePart.View"/>: the view.</summary>
    public SharedView View { get; init; }
}
