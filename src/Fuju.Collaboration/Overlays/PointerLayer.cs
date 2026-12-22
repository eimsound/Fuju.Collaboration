using Fuju.Accessibility;
using Fuju.Graphics;

namespace Fuju.Collaboration;

/// <summary>
/// Other people's pointers and selections, drawn over a page. Created with <see cref="PresenceUI.Pointers"/> and placed last
/// in a <c>Stack</c>.
/// </summary>
/// <remarks>
/// <para>
/// The layer is only a picture. Presses, hovering, tooltips, typing and focus go to the page under it, and assistive
/// technologies do not meet it. It takes no space, so the stack is laid out as it would be without it.
/// </para>
/// <para>
/// Marks are placed in the window's coordinates wherever the layer itself is, and stay in place when the page around it is
/// laid out differently. Moving a mark repaints the layer and lays nothing out. A layer without marks has no nodes, paints
/// nothing and is not called in any frame.
/// </para>
/// </remarks>
public sealed class PointerLayer : Node
{
    // Where a tag starts after and below the tip of its pointer, clear of the arrow; how far above the tip it ends otherwise.
    private const float AfterTip = 12, BelowTip = 16, AboveTip = 2;
    private const float MaxTagWidth = 240;

    private readonly PointerLook _look;
    private readonly Scope? _owner = Scope.Current;
    private List<Shown> _shown = [], _next = [];
    private uint _round;
    private WindowExtensionSlot<Frames>? _frames;
    private bool _moved;
    private Point _origin, _corner;
    private Size _window;

    internal PointerLayer(Func<IReadOnlyList<PointerMark>> marks, PointerLook look)
    {
        ArgumentNullException.ThrowIfNull(marks);
        _look = look;
        IsEnabled = false; // Nothing a look puts in it takes focus or a key.
        this.Width(0).Height(0).AccessibilityHidden(); // A size that is fixed also keeps a change inside it from the page's layout.
        Binding<IReadOnlyList<PointerMark>>.Start(this, marks, static (layer, value) => ((PointerLayer)layer).Show(value));
    }

    /// <inheritdoc/>
    protected override bool HitsContent(float x, float y) => false;

    /// <inheritdoc/>
    protected override Node? HitTestChildren(float lx, float ly) => null; // They would be tried although the layer is not hit.

    /// <inheritdoc/>
    protected override void OnMount() => FollowFrames();

    /// <inheritdoc/>
    protected override void OnUnmount()
    {
        if (_frames is { } slot)
            WindowHost!.SetExtension(slot, null);
        _frames = null;
    }

    /// <inheritdoc/>
    protected override Size MeasureContent(LayoutPass pass, in Constraints constraints, in Edges padding)
    {
        ReadOnlySpan<Node> tags = Children;
        for (int i = 0; i < tags.Length; i++)
        {
            if (tags[i].IsVisible)
                tags[i].Measure(pass, new Constraints(0, MaxTagWidth, 0, float.PositiveInfinity));
        }

        _moved = true;
        return default;
    }

    /// <inheritdoc/>
    protected override void PaintContent(PaintContext context)
    {
        for (int i = 0; i < _shown.Count; i++)
        {
            PointerMark mark = _shown[i].Mark;
            for (int j = 0; j < mark.Selection.Count; j++)
            {
                if (IsFinite(mark.Selection[j]))
                    _look.PaintSelection(context, mark, FromWindow(mark.Selection[j]));
            }
        }

        // Every pointer is in front of every selection, and the tags, which are children, in front of both.
        for (int i = 0; i < _shown.Count; i++)
        {
            PointerMark mark = _shown[i].Mark;
            if (mark.Tip is { } tip && float.IsFinite(tip.X) && float.IsFinite(tip.Y))
                _look.PaintPointer(context, mark, PointFromWindow(tip));
        }
    }

    private void Show(IReadOnlyList<PointerMark> marks)
    {
        int count = marks.Count;
        if (count == 0 && _shown.Count == 0)
            return;

        // The tag of a mark that was there is kept, wherever in the list the mark is now. Nothing the layer shows changes
        // until every new tag is built: a look may throw.
        _next.Clear();
        _round++;
        bool sameTags = count == _shown.Count;
        for (int i = 0; i < count; i++)
        {
            Shown shown = Find(marks[i], i) ?? Build(marks[i]);
            sameTags = sameTags && _shown[i] == shown;
            (shown.Mark, shown.Round) = (marks[i], _round);
            _next.Add(shown);
        }

        if (!sameTags)
        {
            for (int i = 0; i < _shown.Count; i++)
            {
                if (_shown[i].Round == _round)
                    continue;
                if (_shown[i].Tag is { } gone)
                    Detach(gone);
                _shown[i].Scope.Dispose();
            }

            var tags = new List<Node>(count);
            for (int i = 0; i < count; i++)
            {
                if (_next[i].Tag is { } tag)
                    tags.Add(tag);
            }

            ReplaceChildren(tags.ToArray());
        }

        (_shown, _next) = (_next, _shown);
        _next.Clear();
        _moved = true;
        FollowFrames();
        InvalidatePaint();
    }

    /// <summary>
    /// What is shown for a mark with this key, name and colour, looked for first where it most likely is. Each is found once in
    /// a round, so that a second mark with the same key gets a tag of its own.
    /// </summary>
    private Shown? Find(PointerMark mark, int likely)
    {
        if (likely < _shown.Count && IsFor(_shown[likely]))
            return _shown[likely];
        for (int i = 0; i < _shown.Count; i++)
        {
            if (IsFor(_shown[i]))
                return _shown[i];
        }

        return null;

        bool IsFor(Shown shown) => shown.Round != _round &&
            shown.Mark.Key.Equals(mark.Key) && shown.Mark.Name == mark.Name && shown.Mark.Color == mark.Color;
    }

    private Shown Build(PointerMark mark)
    {
        // What the tag binds to state stops with the tag.
        var scope = new Scope(_owner, this);
        Node? tag = scope.Run(() => _look.Tag(mark));
        return new Shown(mark, tag is { IsFragment: true } ? UI.Stack(tag) : tag, scope);
    }

    /// <summary>Is called after each layout of the window while there is a mark, and only then.</summary>
    private void FollowFrames()
    {
        if (WindowHost is not { } host || _shown.Count > 0 == _frames is not null)
            return;
        if (_frames is { } slot)
        {
            host.SetExtension(slot, null);
            _frames = null;
        }
        else
        {
            host.SetExtension(_frames = new WindowExtensionSlot<Frames>(), new Frames(this));
        }
    }

    /// <summary>Puts the tags in their places, once every node above the layer has its own.</summary>
    private void Place()
    {
        Point origin = PointToWindow(default), corner = PointToWindow(new Point(1, 1));
        Size window = WindowHost!.Size;
        if (!_moved && origin == _origin && corner == _corner && window == _window)
            return;
        (_moved, _origin, _corner, _window) = (false, origin, corner, window);

        for (int i = 0; i < _shown.Count; i++)
        {
            if (_shown[i].Tag is not { } tag)
                continue;
            Rect? anchor = Anchor(_shown[i].Mark, out bool pointer);
            tag.IsVisible = anchor is not null;
            if (anchor is { } at)
                tag.SetPosition(PointFromWindow(Beside(at, pointer, tag.BoundsInWindow.Size)));
        }

        InvalidatePaint();
    }

    /// <summary>What a mark's tag stands at: the pointer, else the first part of the selection in the window; null when neither is in it.</summary>
    private Rect? Anchor(PointerMark mark, out bool pointer)
    {
        var window = new Rect(default, _window);
        pointer = mark.Tip is { } tip && window.Contains(tip);
        if (pointer)
            return new Rect(mark.Tip!.Value, default);
        for (int i = 0; i < mark.Selection.Count; i++)
        {
            Rect area = mark.Selection[i];
            if (IsFinite(area) && area.X < window.Right && area.Right >= 0 && area.Y < window.Bottom && area.Bottom >= 0)
                return area;
        }

        return null;
    }

    /// <summary>
    /// Where a tag goes in the window: below a pointer, or above a selection, and on the other side where the window ends.
    /// Along the window's edge it slides, which never brings it over what it stands at.
    /// </summary>
    private Point Beside(Rect at, bool pointer, Size size)
    {
        float x = pointer ? at.X + AfterTip : at.X;
        float below = pointer ? at.Y + BelowTip : at.Bottom;
        float above = at.Y - size.Height - (pointer ? AboveTip : 0);
        bool under = pointer ? below + size.Height <= _window.Height : above < 0;
        return new Point(MathF.Max(0, MathF.Min(x, _window.Width - size.Width)), MathF.Max(0, under ? below : above));
    }

    private Rect FromWindow(Rect area)
    {
        Point start = PointFromWindow(area.Origin), end = PointFromWindow(new Point(area.Right, area.Bottom));
        return new Rect(start.X, start.Y, end.X - start.X, end.Y - start.Y);
    }

    private static bool IsFinite(Rect area) =>
        float.IsFinite(area.X) && float.IsFinite(area.Y) && float.IsFinite(area.Width) && float.IsFinite(area.Height);

    /// <summary>A mark as shown, with what its look built for it.</summary>
    private sealed class Shown(PointerMark mark, Node? tag, Scope scope)
    {
        public readonly Node? Tag = tag;
        public readonly Scope Scope = scope;
        public PointerMark Mark = mark;
        public uint Round; // The last update that had the mark.
    }

    private sealed class Frames(PointerLayer layer) : WindowExtension
    {
        public override void OnAfterLayout() => layer.Place();
    }
}
