namespace Fuju.Collaboration;

/// <summary>Connects <see cref="Participants"/> to the windows of the application.</summary>
/// <example>
/// <code>
/// Rows().SharedArea(people, "list")   // Each row in it with .SharedItem(row.Id).
/// Text("Follow").Clickable(() =&gt; people.Follow(other))
/// PresenceUI.Pointers(() =&gt; people.Marks(ColorOf))
/// </code>
/// </example>
public static class PresenceWindows
{
    /// <summary>
    /// The window the running code belongs to: the one that is being built or whose event is handled, and for a popup the
    /// window it was opened from. The application says there which page it is on, how a followed page opens and whom to
    /// follow. It is the same as long as the window is open.
    /// </summary>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <exception cref="InvalidOperationException">The code runs in no window; see <see cref="WindowIn"/>.</exception>
    public static SharedWindow CurrentWindow(this Participants people) => people.WindowIn(Current());

    /// <summary>The window <see cref="CurrentWindow"/> gives in <paramref name="host"/>, for code that runs outside of it.</summary>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="host">An open window of the application, or a popup of it.</param>
    public static SharedWindow WindowIn(this Participants people, WindowHost host)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(host);
        return LocalWindow.Of(host, people).Window;
    }

    /// <summary>Follows someone in the current window. Other windows stay as they are.</summary>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="participant">Whom to follow.</param>
    public static void Follow(this Participants people, Participant participant) => people.CurrentWindow().Follow(participant);

    /// <summary>
    /// The pointers of everybody else, what they have selected and the item they are using, where the current window shows
    /// it, for <see cref="PresenceUI.Pointers"/>. Selected text is marked line by line in a text field; in text that cannot be
    /// edited, and in a password, the whole item is. What is in no area on this window's page, or out of sight, is left out.
    /// Read in a binding, it is made again when somebody moves, and when the content does, before that is painted.
    /// </summary>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="color">The colour that stands for a participant.</param>
    public static IReadOnlyList<PointerMark> Marks(this Participants people, Func<Participant, Color> color)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(color);
        return LocalWindow.Of(Current(), people).Marks(color);
    }

    private static WindowHost Current() => WindowHost.Current
        ?? throw new InvalidOperationException("The code runs in no window. Call WindowIn with the window that is meant.");
}
