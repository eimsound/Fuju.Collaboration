namespace Fuju.Collaboration;

/// <summary>
/// What a window shows of one shared area, by its content: the item at the start of the visible part, else how far the area
/// is scrolled, or the visible region of a canvas.
/// </summary>
public readonly struct AreaView : IEquatable<AreaView>
{
    /// <summary>The visible part starts within an item. For lists whose items are shared; order and row heights may differ.</summary>
    /// <param name="area">The shared area.</param>
    /// <param name="item">The item at the leading top corner of the visible part.</param>
    /// <param name="x">How much of the item's width lies before the visible part, from 0 to 1.</param>
    /// <param name="y">How much of the item's height lies above the visible part, from 0 to 1.</param>
    public static AreaView AtItem(string area, string item, double x = 0, double y = 0) =>
        new() { Area = area, Item = item, X = x, Y = y };

    /// <summary>The area is scrolled this far. For content without shared items.</summary>
    /// <param name="area">The shared area.</param>
    /// <param name="x">The share of the scrollable distance, from 0 at the leading end to 1; 0 if there is nothing to scroll.</param>
    /// <param name="y">The share of the scrollable distance, from 0 at the top to 1; 0 if there is nothing to scroll.</param>
    public static AreaView Scrolled(string area, double x, double y) => new() { Area = area, X = x, Y = y };

    /// <summary>A region of a canvas is visible. A window with another shape fits all of it in.</summary>
    /// <param name="area">The shared area.</param>
    /// <param name="x">The region's left edge in the canvas's own coordinates.</param>
    /// <param name="y">The region's top edge.</param>
    /// <param name="width">The region's width, above 0.</param>
    /// <param name="height">The region's height, above 0.</param>
    public static AreaView Region(string area, double x, double y, double width, double height) =>
        new() { Area = area, X = x, Y = y, Width = width, Height = height };

    /// <summary>The shared area.</summary>
    public string Area { get; init; }

    /// <summary>The item the visible part starts in, or <see langword="null"/> for a scrolled area or a canvas.</summary>
    public string? Item { get; init; }

    /// <summary>The position in the item, the scrolled share, or the region's left edge.</summary>
    public double X { get; init; }

    /// <summary>The position in the item, the scrolled share, or the region's top edge.</summary>
    public double Y { get; init; }

    /// <summary>The width of a canvas's visible region, else 0.</summary>
    public double Width { get; init; }

    /// <summary>The height of a canvas's visible region, else 0.</summary>
    public double Height { get; init; }

    /// <summary>Whether this is a canvas's visible region.</summary>
    public bool IsRegion => Item is null && Width > 0 && Height > 0;

    internal bool IsValid => Area is not null
        && double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Width) && double.IsFinite(Height);

    /// <inheritdoc/>
    public bool Equals(AreaView other) =>
        Area == other.Area && Item == other.Item && X.Equals(other.X) && Y.Equals(other.Y)
        && Width.Equals(other.Width) && Height.Equals(other.Height);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is AreaView other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Area, Item, X, Y, Width, Height);

    /// <summary>Whether two views are equal.</summary>
    public static bool operator ==(AreaView left, AreaView right) => left.Equals(right);

    /// <summary>Whether two views differ.</summary>
    public static bool operator !=(AreaView left, AreaView right) => !left.Equals(right);
}
