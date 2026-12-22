using Fuju.Graphics;
using Fuju.Theming;

namespace Fuju.Collaboration;

/// <summary>
/// How a <see cref="PointerLayer"/> draws its marks. Derive to change a part: each member left alone keeps the plain look.
/// Whatever it draws or builds is a picture, which nobody can press, focus or read with assistive technologies.
/// </summary>
public class PointerLook
{
    private static PointerLook? s_default;
    private static VectorPath? s_arrow;

    /// <summary>The plain look: an arrow, a name on the mark's colour, and a tint over what is selected.</summary>
    public static PointerLook Default => s_default ??= new PointerLook();

    /// <summary>
    /// Builds what stands beside the pointer, or beside the selection of a mark without one; null for nothing. It is built
    /// once for each <see cref="PointerMark.Key"/> and again when the name or the colour changes, not when the pointer
    /// moves: what else changes in it, bind to state. It is given at most 240 logical pixels of width.
    /// </summary>
    public virtual Node? Tag(PointerMark mark) =>
        UI.Text(mark.Name)
            .TextStyle(ThemeTextStyles.Small)
            .MaxLines(1)
            .Color(Contrasting(mark.Color))
            .Padding(new Insets(6, 2, 6, 2))
            .Background(mark.Color)
            .CornerRadius(4);

    /// <summary>Draws the pointer, with its hot spot at <paramref name="tip"/>.</summary>
    public virtual void PaintPointer(PaintContext context, PointerMark mark, Point tip)
    {
        VectorPath arrow = s_arrow ??= new PathBuilder()
            .MoveTo(0, 0).LineTo(4.5f, 15).LineTo(7.5f, 8.5f).LineTo(14, 5.5f).Close().ToPath();
        context.StrokePath(arrow, tip, 1, Contrasting(mark.Color), 2, StrokeJoin.Round); // Seen on its own colour too.
        context.FillPath(arrow, tip, 1, mark.Color);
    }

    /// <summary>Draws one rectangle of the selection; without a width it is an insertion point.</summary>
    public virtual void PaintSelection(PaintContext context, PointerMark mark, Rect area)
    {
        if (area.Width <= 0)
            context.FillRect(new Rect(area.X - 1, area.Y, 2, area.Height), mark.Color);
        else
            context.FillQuad(area, mark.Color.WithAlpha(mark.Color.A * 0.25f), mark.Color, new Edges(1), new CornerRadii(2));
    }

    /// <summary>Black or white, whichever is read better on a colour.</summary>
    protected static Color Contrasting(Color color) =>
        0.299f * color.R + 0.587f * color.G + 0.114f * color.B > 0.6f ? Color.Black : Color.White;
}
