using Fuju.Input;

namespace Fuju.Collaboration;

/// <summary>The name of an item, attached to the node that shows it.</summary>
internal sealed class ItemNode : Node
{
    private static readonly ContextKey<bool> s_private = new(false);

    private readonly Node _node;
    private AreaNode? _area;

    public ItemNode(Node node, string? name)
    {
        _node = node;
        Name = name;
        MarkAsFragment();
    }

    /// <summary>The name, or null for an item that is private.</summary>
    public string? Name { get; }

    public Rect InWindow => _node.BoundsInWindow;

    public static void Attach(Node node, ItemNode item)
    {
        node.AttachFragment(item);
        if (item.Name is null)
            node.Provide(s_private, true);
    }

    /// <summary>Whether a node is within a private item, also in a popup that was opened from there.</summary>
    public static bool IsPrivate(Node node) => s_private.Get(node);

    /// <summary>The item named on a node, if any.</summary>
    public static ItemNode? On(Node node)
    {
        for (Node? fragment = node.AttachedFragment; fragment is not null; fragment = fragment.AttachedFragment)
        {
            if (fragment is ItemNode item)
                return item;
        }

        return null;
    }

    /// <summary>A point of the window as shares of the item's size, from its leading top corner.</summary>
    public Place At(Point window)
    {
        Point at = _node.PointFromWindow(window);
        Size size = _node.Bounds.Size;
        double x = size.Width > 0 ? at.X / size.Width : 0;
        return new Place(null, Name, _node.IsRightToLeft ? 1 - x : x, size.Height > 0 ? at.Y / size.Height : 0);
    }

    /// <summary>The point of the item at shares of its size, in the item's own coordinates.</summary>
    public Point PointAt(double x, double y)
    {
        Size size = _node.Bounds.Size;
        x = Math.Clamp(x, 0, 1);
        return new Point((float)((_node.IsRightToLeft ? 1 - x : x) * size.Width), (float)(Math.Clamp(y, 0, 1) * size.Height));
    }

    public Point ToWindow(double x, double y) => _node.PointToWindow(PointAt(x, y));

    /// <summary>Whether the item is a node or within it.</summary>
    public bool IsIn(Node node) => node.IsAncestorOrSelf(_node);

    /// <summary>
    /// Adds where selected text is in a part of the window: each line of it there, or the text cursor. False if the item has
    /// no text to edit, or one that is kept from input methods, as a password is.
    /// </summary>
    public bool AddText(int anchor, int caret, Rect seen, List<Rect> to)
    {
        if (FindText(_node) is not { } node || node is not ITextInputTarget { Content: { IsAvailable: true } content } text)
            return false;
        if (AreaNode.Clip(node.BoundsInWindow, seen) is not { } visible)
            return true;
        int at = Math.Clamp(Math.Min(anchor, caret), 0, content.Length); // The text here can be shorter than theirs.
        int end = Math.Clamp(Math.Max(anchor, caret), at, content.Length);
        if (at == end)
        {
            Add(text.TextBounds(at, 0) with { Width = 0 });
            return true;
        }

        // Fuju tells where a range is on its first line: go from one line to the next, over those that are in sight.
        float top = node.PointFromWindow(visible.Origin).Y, bottom = node.PointFromWindow(new Point(visible.Right, visible.Bottom)).Y;
        for (at = FirstBelow(text, at, end, top); at < end;)
        {
            Rect line = text.TextBounds(at, 0);
            if (line.Y >= bottom)
                break;
            int next = Math.Max(at + 1, FirstBelow(text, at, end, line.Bottom)); // Onwards, whatever a control answers.
            Add(text.TextBounds(at, next - at));
            at = next;
        }

        return true;

        void Add(Rect line)
        {
            Point from = node.PointToWindow(line.Origin), until = node.PointToWindow(new Point(line.Right, line.Bottom));
            if (AreaNode.Clip(new Rect(from.X, from.Y, until.X - from.X, until.Y - from.Y), visible) is { } shown && !to.Contains(shown))
                to.Add(shown);
        }
    }

    /// <summary>Scrolls so that the point at shares of the item's size is at the start of what is visible.</summary>
    public void ScrollToStart(Scroller scroller, double x, double y)
    {
        // This fragment has no size and nothing is placed by it, so it can stand at the point to scroll to.
        SetPosition(PointAt(x, y));
        scroller.ScrollIntoView(this, ScrollAlignment.Start);
    }

    protected override void OnMount()
    {
        if (AreaNode.Around(_node) is not { } area)
            return;
        if (Name is null && area.Contains(_node))
            area.Private.Add(this);
        else if (Name is not null && area.Shares(_node))
            area.Items[Name] = this;
        else
            return;
        _area = area;
    }

    protected override void OnUnmount()
    {
        if (Name is null)
            _area?.Private.Remove(this);
        else if (_area is { } area && area.Items.TryGetValue(Name, out ItemNode? shown) && shown == this)
            area.Items.Remove(Name);
        _area = null;
    }

    /// <summary>
    /// The first index from <paramref name="at"/> on whose line ends below a height in the text's node, or
    /// <paramref name="end"/>.
    /// </summary>
    private static int FirstBelow(ITextInputTarget text, int at, int end, float y)
    {
        // An index further on is never on an earlier line. The next line is mostly some dozens of characters away.
        int first = at, step = 64;
        while (at < end && text.TextBounds(at, 0).Bottom <= y)
        {
            first = at + 1;
            at = Math.Min(end, at + step);
            step *= 2;
        }

        while (first < at)
        {
            int middle = first + ((at - first) / 2);
            if (text.TextBounds(middle, 0).Bottom <= y)
                first = middle + 1;
            else
                at = middle;
        }

        return at;
    }

    private static Node? FindText(Node node)
    {
        if (node is ITextInputTarget)
            return node;
        foreach (Node child in node.Children)
        {
            if (FindText(child) is { } found)
                return found;
        }

        return null;
    }
}
