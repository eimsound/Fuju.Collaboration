using System.Globalization;

namespace Fuju.Collaboration;

/// <summary>
/// Modifiers that share parts of an interface with other <see cref="Participants"/>: which parts, and what the things in
/// them are called.
/// </summary>
/// <remarks>
/// <para>
/// A shared area reports where the pointer is in it and what it shows, by the names given here, and a window that follows
/// someone brings its area of the same name to the same content. Rows can be in another order and of another height there.
/// Nothing outside a shared area is reported.
/// </para>
/// <para>
/// Following ends when the person does something in a shared area or in a popup opened from it: presses, scrolls, pinches,
/// types, drops something, or uses assistive technology. Moving the pointer does not end it, and neither does what the
/// program does. Where they change what an area shows from elsewhere, with a button in a toolbar, say, only the application
/// knows: it calls <c>node.FindSharedArea()?.Operated()</c>.
/// </para>
/// </remarks>
public static class AreaModifiers
{
    /// <summary>
    /// Shares what a node shows. Put it on the node that scrolls: a list, or a scroll view. A scroll view that zooms is
    /// followed by the region it shows, one with shared items by the item at its start, any other by how far it is scrolled.
    /// </summary>
    /// <param name="node">The node, not yet in a window.</param>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="area">The name of the area, unique on its page and the same in every window that shows this content.</param>
    public static T SharedArea<T>(this T node, Participants people, string area)
        where T : Node
    {
        AreaNode.Attach(node, new AreaNode(node, people, area));
        return node;
    }

    /// <summary>
    /// Shares what a list shows, and finds rows it has not created yet: the list's keys are the names its rows are shared
    /// under with <see cref="SharedItem{T, TItem}(T, TItem)"/>.
    /// </summary>
    /// <param name="list">The list, not yet in a window.</param>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="area">The name of the area, unique on its page and the same in every window that shows this content.</param>
    public static ListNode<T, TKey> SharedArea<T, TKey>(this ListNode<T, TKey> list, Participants people, string area)
        where TKey : notnull, IParsable<TKey>
    {
        AreaNode.Attach(list, new AreaNode(list, people, area)
        {
            IndexOf = item => TKey.TryParse(item, CultureInfo.InvariantCulture, out TKey? key) ? list.IndexOf(key) : -1,
        });
        return list;
    }

    /// <summary>
    /// Shares a canvas that pans and zooms by itself. Pointers and the visible region are passed on in the canvas's own
    /// coordinates, so they mean the same at another zoom and size.
    /// </summary>
    /// <param name="canvas">The node, not yet in a window.</param>
    /// <param name="people">The participants. The person at this device must be one of them.</param>
    /// <param name="area">The name of the area, unique on its page and the same in every window that shows this content.</param>
    /// <param name="visible">The region that fills the node now, in the canvas's own coordinates.</param>
    /// <param name="show">Pans and zooms so that all of a region is visible.</param>
    public static T SharedArea<T>(this T canvas, Participants people, string area, Func<Rect> visible, Action<Rect> show)
        where T : Node
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(show);
        AreaNode.Attach(canvas, new AreaNode(canvas, people, area) { VisibleRegion = visible, ShowRegion = show });
        return canvas;
    }

    /// <summary>Names what a node in a shared area shows: a row, a card, a field.</summary>
    /// <param name="node">The node, not yet in a window.</param>
    /// <param name="item">
    /// The application's own stable name for it, unique in its area and fit to be seen by whoever may see the item.
    /// <see langword="null"/> keeps it private with everything in it, other items and areas included: no pointer, position,
    /// selection or use there is reported, and none while it is at the start of what is in sight.
    /// </param>
    public static T SharedItem<T>(this T node, string? item)
        where T : Node
    {
        ArgumentNullException.ThrowIfNull(node);
        ItemNode.Attach(node, new ItemNode(node, item));
        return node;
    }

    /// <inheritdoc cref="SharedItem{T}(T, string?)"/>
    /// <param name="node">The node, not yet in a window.</param>
    /// <param name="item">The application's own stable identifier, such as a number or a <see cref="Guid"/>, unique in its area.</param>
    public static T SharedItem<T, TItem>(this T node, TItem item)
        where T : Node
        where TItem : IFormattable =>
        node.SharedItem(item.ToString(null, CultureInfo.InvariantCulture));

    /// <summary>
    /// The shared area around a node, or the one the popup it is in was opened from; <see langword="null"/> outside every
    /// shared area. Through it the application says what is selected there, which item is in use, and that the person did
    /// something to it from elsewhere. Within a private item only the last counts, and what is selected or in use is
    /// forgotten.
    /// </summary>
    /// <param name="node">A node in a window.</param>
    public static SharedArea? FindSharedArea(this Node node) => AreaNode.Around(node)?.For(node);
}
