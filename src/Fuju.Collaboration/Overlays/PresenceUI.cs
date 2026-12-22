using Fuju.Styling;
using Fuju.Theming;

namespace Fuju.Collaboration;

/// <summary>
/// The parts that show other people in a window. Import them as the core's factories are:
/// <c>using static Fuju.Collaboration.PresenceUI;</c>.
/// </summary>
public static class PresenceUI
{
    private static Style? s_button;

    /// <summary>
    /// A layer that draws other pointers and selections over a page: <c>Stack(page, Pointers(() =&gt; marks))</c>, last in the
    /// stack. It takes no input, focus or space, and assistive technologies do not meet it.
    /// </summary>
    /// <param name="marks">The marks to show, later ones in front; read again whenever state it read changes.</param>
    /// <param name="look">How the marks look, or null for <see cref="PointerLook.Default"/>.</param>
    public static PointerLayer Pointers(Func<IReadOnlyList<PointerMark>> marks, PointerLook? look = null) =>
        new(marks, look ?? PointerLook.Default);

    /// <summary>
    /// A button that stops following someone, in the core's own look. Put it beside the <see cref="Pointers"/> layer and not
    /// in it, where nothing can be pressed.
    /// </summary>
    /// <param name="label">What it says, in the user's language: it is also the name assistive technologies give it.</param>
    /// <param name="stop">Stops following.</param>
    public static StackLayout StopFollowing(string label, Action stop) => StopFollowing(UI.Text(label), stop);

    /// <inheritdoc cref="StopFollowing(string, Action)"/>
    /// <param name="label">What it says, read again whenever state it read changes: the followed person, the language.</param>
    /// <param name="stop">Stops following.</param>
    public static StackLayout StopFollowing(Func<string> label, Action stop) => StopFollowing(UI.Text(label), stop);

    private static StackLayout StopFollowing(TextNode label, Action stop) =>
        UI.Stack(label).AlignItems(Align.Center).Style(Button).Clickable(stop);

    /// <summary>Opaque, for it may float over a page; the border and the words show its state, on that same surface.</summary>
    private static Style Button => s_button ??= new Style()
        .Background(ThemeColors.Surface)
        .Foreground(ThemeColors.Foreground)
        .Border(1, ThemeColors.StrongBorder)
        .CornerRadius(ThemeMetrics.CornerRadius)
        .Padding(new Insets(12, 6, 12, 6))
        .Hover(static s => s.Foreground(ThemeColors.Accent).Border(1, ThemeColors.Accent))
        .Pressed(static s => s.Foreground(ThemeColors.ForegroundSecondary).Border(1, ThemeColors.Accent))
        .Disabled(static s => s.Foreground(ThemeColors.ForegroundDisabled).Border(1, ThemeColors.SurfaceBorder))
        .FocusVisible(static s => s.FocusVisual());
}
