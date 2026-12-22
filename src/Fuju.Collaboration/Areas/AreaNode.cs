using Fuju.Input;

namespace Fuju.Collaboration;

/// <summary>
/// A shared area, attached to the node that shows it. It turns places in the window into places in the content for the
/// model's <see cref="SharedArea"/> and back, and goes where that has a goal.
/// </summary>
internal sealed class AreaNode : Node
{
    private const float Rounding = 0.5f; // What is less than this in sight is there only because positions are rounded.

    private static readonly ContextKey<AreaNode?> s_around = new(null);

    private readonly Node _node;
    private readonly string _name;
    private readonly Signal<int> _opened = new(0);
    private Effect? _attention;
    private SharedArea? _mute;
    private bool _isOpen;
    private bool _isPublic; // With the page, what the window was on at the last layout.
    private string? _page;
    private (string? Page, bool IsPrivate) _mountedOn;
    private Point? _pointer; // In the window, while it is over the node.
    private AreaView? _goal; // What was gone to last, and what the node showed then.
    private ItemNode? _goalItem;
    private int _goalIndex;
    private AreaView? _arrived;
    private string? _held;

    public AreaNode(Node node, Participants people, string name)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _node = node;
        _name = name;
        People = people;
        MarkAsFragment();
    }

    public Participants People { get; }

    /// <summary>The index of an item in a list, which may have no node for it yet, or -1.</summary>
    public Func<string, int>? IndexOf { get; init; }

    public Func<Rect>? VisibleRegion { get; init; }

    public Action<Rect>? ShowRegion { get; init; }

    /// <summary>The items that have a node now.</summary>
    public Dictionary<string, ItemNode> Items { get; } = [];

    /// <summary>The private items that have a node now.</summary>
    public List<ItemNode> Private { get; } = [];

    /// <summary>The area in the model, from the first time the node is in a window. It is closed while nothing here is shared.</summary>
    public SharedArea? Shared { get; private set; }

    /// <summary>
    /// Whether the area is shared: not within a private item, and not on its way out with the page that was here before.
    /// </summary>
    public bool IsOpen => _isOpen;

    /// <summary>
    /// Whether the window is still on the public page it was on at the last layout. Only a layout shows which areas have
    /// gone with the page before, so until then nothing is told of any.
    /// </summary>
    private bool IsSettled => _isPublic && Shared!.Window is { IsPrivate: false } window && window.Page == _page;

    private bool IsLeadingRight => _node.IsRightToLeft && VisibleRegion is null;

    public static void Attach(Node node, AreaNode area)
    {
        node.AttachFragment(area);
        node.Provide(s_around, area);
        node.AddInteractionFollower(area);
        node.OnPointerMoved(area.Moved);
        node.OnScroll(area.Scrolled, first: true);
    }

    /// <summary>The shared area around a node, also from inside a popup that was opened from it.</summary>
    public static AreaNode? Around(Node node) => s_around.Get(node);

    /// <summary>What the application speaks through at a node. Within a private item nothing that is set there is passed on.</summary>
    public SharedArea? For(Node node) =>
        Shared is { } shared && ItemNode.IsPrivate(node) ? _mute ??= Mute(shared.Window) : Shared;

    public bool Contains(Node node) => _node.IsAncestorOrSelf(node);

    /// <summary>Whether a node belongs to what this area shares. Nothing within a private item does.</summary>
    public bool Shares(Node node) => IsShared(node, out _);

    /// <summary>The part of a rectangle within another one, or null. A text cursor, which has no width, is kept.</summary>
    public static Rect? Clip(Rect rect, Rect area)
    {
        float left = MathF.Max(rect.X, area.X), right = MathF.Min(rect.Right, area.Right);
        float top = MathF.Max(rect.Y, area.Y), bottom = MathF.Min(rect.Bottom, area.Bottom);
        return right >= left && bottom > top ? new Rect(left, top, right - left, bottom - top) : null;
    }

    /// <summary>Runs after each layout of the window, when everything has its place.</summary>
    public void AfterLayout()
    {
        bool isShared = !ItemNode.IsPrivate(_node) && !IsLeaving();
        if (isShared && !_isOpen)
            Open(Shared!.Window); // It came back before it was gone.
        else if (!isShared && _isOpen)
            Close();
        if (!isShared)
            return;

        SharedArea shared = Shared!;
        (_page, _isPublic) = (shared.Window.Page, !shared.Window.IsPrivate);
        AreaView? showing = Showing(out bool isPrivate);
        shared.View = isPrivate ? null : showing;
        if (_pointer is { } pointer)
            shared.Pointer = PlaceAt(pointer); // The content may have moved under a pointer that rests.

        if (shared.Goal is not { } goal)
        {
            _goal = null;
            return;
        }

        // A list moves in its next layout, and an item can be a part of a row that is only created there: go again until
        // that changes nothing. A row may also come later than the news that they are looking at it.
        ItemNode? item = goal.Item is { } name ? Items.GetValueOrDefault(name) : null;
        int index = goal.Item is null || item is not null ? -1 : IndexOf?.Invoke(goal.Item) ?? -1;
        if (goal == _goal && item == _goalItem && index == _goalIndex && showing == _arrived)
            return;
        GoTo(goal, item, index);
        (_goal, _goalItem, _goalIndex) = (goal, item, index);
        _arrived = Showing(out isPrivate);
        shared.View = isPrivate ? null : _arrived;
    }

    /// <summary>Where a place is in the window, or null if it is not here or scrolled out of sight.</summary>
    public Point? Find(in Place place)
    {
        ItemNode? item = null;
        if (place.Item is not null && !Items.TryGetValue(place.Item, out item))
            return null;
        Point at = item?.ToWindow(place.X, place.Y) ?? FromContent(place.X, place.Y);
        return SeenIn(item).Contains(at) ? at : null;
    }

    /// <summary>Adds where the visible part of a selection is in the window: the item, or each line of the text.</summary>
    public void Find(in SharedSelection selection, List<Rect> to)
    {
        if (!Items.TryGetValue(selection.Item, out ItemNode? item))
            return;
        Rect seen = SeenIn(item);
        if (selection.IsText && item.AddText(selection.Anchor, selection.Caret, seen, to))
            return;
        if (Clip(item.InWindow, seen) is { } at && !to.Contains(at))
            to.Add(at);
    }

    /// <summary>A pointer went down on a node. The item it is in is in use until <see cref="Release"/>.</summary>
    public void Hold(Node pressed)
    {
        if (IsSettled && IsShared(pressed, out ItemNode? item) && item is not null)
            Shared!.Active = _held = item.Name;
    }

    public void Release()
    {
        if (_held is not null && Shared!.Active == _held) // Unless the application has said something else.
            Shared.Active = null;
        _held = null;
    }

    protected override void OnMount()
    {
        SharedWindow window = LocalWindow.Of(WindowHost!, People).Window;
        _mountedOn = (window.Page, window.IsPrivate);
        if (ItemNode.IsPrivate(_node))
            Shared = Mute(window);
        else
            Open(window);
        WindowWatch.On(WindowHost!).Areas.Add(this);
        _attention = Effect.Start(() =>
        {
            // A new goal is gone to after the next layout. The view is gone when the window has moved to another page, and
            // is not told while that is private.
            _ = _opened.Value;
            _ = window.Page;
            _ = window.IsPrivate;
            if (Shared!.View is null | Shared.Goal != _goal)
                _node.InvalidatePaint();
        });
    }

    protected override void OnUnmount()
    {
        _attention?.Dispose();
        WindowWatch.On(WindowHost!).Areas.Remove(this);
        Close();
        _mute = null;
    }

    private void Open(SharedWindow window)
    {
        Shared = window.Share(_name);
        _isOpen = true;
        _opened.Value++;
    }

    private void Close()
    {
        Shared?.Dispose(); // Kept: a popup opened from here may outlive the node, and what is done in it still counts.
        _isOpen = _isPublic = false;
        _held = null;
        _pointer = null;
        _goal = _arrived = null;
        _goalItem = null;
    }

    /// <summary>An area that forgets what is set in it. That the person did something there counts all the same.</summary>
    private SharedArea Mute(SharedWindow window)
    {
        var area = new SharedArea(window, _name);
        Participants.Untracked(area.Dispose);
        return area;
    }

    /// <summary>
    /// Whether the node is only still painted: it, or something around it, plays the animation it goes away with. A popup
    /// goes with the page it was opened on.
    /// </summary>
    private bool IsLeaving()
    {
        for (Node? at = _node; at is not null; at = at.Parent)
        {
            if (at.IsExiting)
                return true;
        }

        return WindowHost != WindowHost!.TopLevel && _mountedOn != (Shared!.Window.Page, Shared.Window.IsPrivate);
    }

    // The node's hover or press changed. Fuju tells no handler that the pointer left.
    protected override void OnStateSourceChanged()
    {
        if (_node.IsHovered || Shared is null)
            return;
        _pointer = null;
        Shared.Pointer = null;
    }

    /// <summary>Whether a node belongs to what this area shares, and the item it is in, if any.</summary>
    private bool IsShared(Node node, out ItemNode? item)
    {
        item = null;
        if (Around(node) != this || ItemNode.IsPrivate(node))
            return false; // Outside, in an area within this one, or private.
        for (Node? at = node; at is not null; at = at.Parent)
        {
            item ??= ItemNode.On(at);
            if (at == _node)
                return true;
        }

        return false; // In something that was opened from here and is in front.
    }

    private Place? PlaceAt(Point window)
    {
        if (!IsSettled || IsPrivateAt(window) || WindowHost!.HitTest(window) is not { } hit || !IsShared(hit, out ItemNode? item))
            return null;
        return item?.At(window) ?? ToContent(window);
    }

    /// <summary>Whether a point is over a private item in sight, also over one that lets the pointer through.</summary>
    private bool IsPrivateAt(Point window)
    {
        foreach (ItemNode item in Private)
        {
            if (Clip(item.InWindow, SeenIn(item)) is { } at && at.Contains(window))
                return true;
        }

        return false;
    }

    private bool HasPrivateIn(Rect area)
    {
        foreach (ItemNode item in Private)
        {
            if (Clip(item.InWindow, area) is { Width: > Rounding, Height: > Rounding })
                return true;
        }

        return false;
    }

    private void Moved(PointerEventArgs e)
    {
        _pointer = e.WindowPosition;
        Shared!.Pointer = PlaceAt(e.WindowPosition);
    }

    // What is left of an earlier flick would pull the window away from the person it follows. A scroll of the person's own
    // has ended that before it comes here.
    private void Scrolled(ScrollEventArgs e)
    {
        if (e.IsMomentum && Shared!.Window.Following is not null)
            e.Handled = true;
    }

    /// <summary>
    /// What the node shows now, or null if it shows nothing. It is private, and only for this window to know, where a private
    /// item is at the start, or is in sight and the position is not that of an item.
    /// </summary>
    private AreaView? Showing(out bool isPrivate)
    {
        isPrivate = !_isPublic;
        if (!_node.IsEffectivelyVisible)
            return null;
        if (VisibleRegion is { } visible)
        {
            isPrivate |= HasPrivateIn(_node.BoundsInWindow);
            Rect region = visible();
            return region.IsEmpty ? null : AreaView.Region(_name, region.X, region.Y, region.Width, region.Height);
        }

        if (_node is not Scroller scroller)
            return AreaView.Scrolled(_name, 0, 0);
        Point offset = scroller.ScrollOffset, end = scroller.MaxScrollOffset;
        if (_node is ScrollViewNode view && Zooms(view))
        {
            isPrivate |= HasPrivateIn(view.BoundsInWindow);
            float zoom = view.ZoomFactor;
            Size size = view.ViewportSize;
            return size.Width <= 0 || size.Height <= 0 ? null : AreaView.Region(_name, offset.X / zoom, offset.Y / zoom, size.Width / zoom, size.Height / zoom);
        }

        if (ItemAtStart(scroller, out Point start) is { } item)
        {
            isPrivate |= item.Name is null;
            return AreaView.AtItem(_name, item.Name ?? "", start.X, start.Y);
        }

        return AreaView.Scrolled(_name, end.X > 0 ? offset.X / end.X : 0, end.Y > 0 ? offset.Y / end.Y : 0);
    }

    /// <summary>The item at the start of what is in sight, shared or private, and how much of it is before that.</summary>
    private ItemNode? ItemAtStart(Scroller scroller, out Point start)
    {
        Rect area = Body(scroller);
        bool isAcross = scroller is ListNode { FlowOrientation: Orientation.Horizontal } || scroller.Axes == ScrollAxes.Horizontal;
        ItemNode? first = null;
        float main = 0, cross = 0, before = 0;
        start = default;
        foreach (ItemNode item in Items.Values.Concat(Private))
        {
            Rect at = item.InWindow;
            if (Clip(at, area) is not { Width: > Rounding, Height: > Rounding })
                continue;
            float x = IsLeadingRight ? area.Right - at.Right : at.X - area.X;
            float y = at.Y - area.Y;
            float along = isAcross ? x : y, beside = MathF.Max(0, isAcross ? y : x), ahead = MathF.Max(0, along);

            // The nearest to the corner. Of those that reach it the one that began first: a row, not a field in it.
            if (first is not null && (ahead != main ? ahead > main : beside != cross ? beside > cross : along >= before))
                continue;
            (first, main, cross, before) = (item, ahead, beside, along);
            start = new Point(Math.Clamp(-x / at.Width, 0, 1), Math.Clamp(-y / at.Height, 0, 1));
        }

        return first;
    }

    /// <summary>The part of the window where an item can be seen here, or what is beside the items.</summary>
    private Rect SeenIn(ItemNode? item)
    {
        if (_node is not ListNode list || PinnedHeader(list) is not { } header)
            return _node.BoundsInWindow;
        return item is not null && item.IsIn(header) ? Viewport(list) : Body(list); // A header hides what passes under it.
    }

    /// <summary>
    /// Where the window shows what is scrolled: within the padding and, in a list, after the header pinned at its start.
    /// Fuju scrolls an item to the start of the same part.
    /// </summary>
    private Rect Body(Scroller scroller)
    {
        Rect area = Viewport(scroller);
        if (scroller is not ListNode list || PinnedHeader(list)?.BoundsInWindow is not { } header)
            return area;
        if (list.FlowOrientation == Orientation.Vertical)
            return new Rect(area.X, header.Bottom, area.Width, area.Bottom - header.Bottom);
        return IsLeadingRight
            ? new Rect(area.X, area.Y, header.X - area.X, area.Height)
            : new Rect(header.Right, area.Y, area.Right - header.Right, area.Height);
    }

    private static Rect Viewport(Scroller scroller)
    {
        Edges padding = scroller.ContentPadding.Resolve(scroller.IsRightToLeft ? LayoutDirection.RightToLeft : LayoutDirection.LeftToRight);
        Size size = scroller.Bounds.Size;
        Point from = scroller.PointToWindow(new Point(padding.Left, padding.Top));
        Point to = scroller.PointToWindow(new Point(size.Width - padding.Right, size.Height - padding.Bottom));
        return new Rect(from.X, from.Y, to.X - from.X, to.Y - from.Y);
    }

    /// <summary>The header a list keeps in sight while the rows of its section pass under it, or null.</summary>
    private static Node? PinnedHeader(ListNode list)
    {
        if (list.PinnedHeaderIndex < 0)
            return null;

        // The rows are in the list's order, and of those before the header none reaches into the viewport.
        Rect area = Viewport(list);
        foreach (Node row in list.Children)
        {
            if (row.IsVisible && Clip(row.BoundsInWindow, area) is { Width: > Rounding, Height: > Rounding })
                return row;
        }

        return null;
    }

    private void GoTo(in AreaView goal, ItemNode? item, int index)
    {
        if (goal.IsRegion)
        {
            if (ShowRegion is { } show)
                show(new Rect((float)goal.X, (float)goal.Y, (float)goal.Width, (float)goal.Height));
            else if (_node is ScrollViewNode view && Zooms(view))
                Show(view, goal);
        }
        else if (_node is not Scroller scroller)
        {
            return;
        }
        else if (goal.Item is null)
        {
            Point end = scroller.MaxScrollOffset;
            scroller.ScrollTo((float)(Math.Clamp(goal.X, 0, 1) * end.X), (float)(Math.Clamp(goal.Y, 0, 1) * end.Y));
        }
        else if (item is not null)
        {
            item.ScrollToStart(scroller, goal.X, goal.Y);
        }
        else if (index >= 0)
        {
            // The list measures the row as it creates it, so the first frame that shows it has the right part of it.
            var list = (ListNode)scroller;
            double along = list.FlowOrientation == Orientation.Vertical ? goal.Y : goal.X;
            list.ScrollToIndex(index, ScrollAlignment.Start, along > 0 ? (float)Math.Min(along, 1) : 0);
        }
    }

    private static bool Zooms(ScrollViewNode view) => view.ZoomMode == ScrollZoomMode.Enabled || view.ZoomFactor != 1;

    /// <summary>Fits a region of the content into a scroll view, in the middle where the window has another shape.</summary>
    private static void Show(ScrollViewNode view, in AreaView region)
    {
        Size size = view.ViewportSize;
        view.ChangeZoom((float)Math.Min(size.Width / region.Width, size.Height / region.Height));
        float zoom = view.ZoomFactor;
        Point end = view.MaxScrollOffset;
        view.ScrollTo(
            (float)Math.Clamp(((region.X + (region.Width / 2)) * zoom) - (size.Width / 2), 0, end.X),
            (float)Math.Clamp(((region.Y + (region.Height / 2)) * zoom) - (size.Height / 2), 0, end.Y));
    }

    /// <summary>What a position in a list lacks to be one in its content: how far that is scrolled, less the padding.</summary>
    private Point ListOffset => _node is ListNode { ScrollOffset: var offset, ContentPadding: var padding }
        ? new Point(offset.X - padding.Start, offset.Y - padding.Top)
        : default;

    // A position without an item: in a canvas its own coordinates, else those of what is scrolled, from the leading edge.
    private Place ToContent(Point window)
    {
        Node content = (_node as ScrollViewNode)?.Content ?? _node;
        Point at = content.PointFromWindow(window);
        Size size = content.Bounds.Size;
        if (VisibleRegion?.Invoke() is { } region)
            return new Place(null, null, region.X + (at.X / size.Width * region.Width), region.Y + (at.Y / size.Height * region.Height));
        Point scrolled = ListOffset;
        return new Place(null, null, (IsLeadingRight ? size.Width - at.X : at.X) + scrolled.X, at.Y + scrolled.Y);
    }

    private Point FromContent(double x, double y)
    {
        Node content = (_node as ScrollViewNode)?.Content ?? _node;
        Size size = content.Bounds.Size;
        if (VisibleRegion?.Invoke() is { } region)
            return content.PointToWindow(new Point((float)((x - region.X) / region.Width * size.Width), (float)((y - region.Y) / region.Height * size.Height)));
        Point scrolled = ListOffset;
        x -= scrolled.X;
        return content.PointToWindow(new Point((float)(IsLeadingRight ? size.Width - x : x), (float)(y - scrolled.Y)));
    }
}
