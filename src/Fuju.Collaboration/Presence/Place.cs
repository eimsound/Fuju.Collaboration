namespace Fuju.Collaboration;

/// <summary>
/// A spot in shared content, named by what is there: an area, an item in it and a position within the item. It means the
/// same content in a window with another size, order, row height or scroll position.
/// </summary>
/// <remarks>
/// The names are the application's own stable ones, an entry's identifier and not its row number. Only what the application
/// names here is ever passed on, so a name must be fit to be seen by whoever may see the item.
/// </remarks>
public readonly struct Place : IEquatable<Place>
{
    /// <summary>Names a spot.</summary>
    /// <param name="Area">The shared area it is in.</param>
    /// <param name="Item">The item in the area, or <see langword="null"/> for a position in the area itself.</param>
    /// <param name="X">The horizontal position; see <see cref="X"/>.</param>
    /// <param name="Y">The vertical position; see <see cref="Y"/>.</param>
    public Place(string? Area, string? Item = null, double X = 0, double Y = 0)
    {
        this.Area = Area;
        this.Item = Item;
        this.X = X;
        this.Y = Y;
    }

    /// <summary>
    /// The page the area is on, or <see langword="null"/> in an application without pages. A window fills it in for what is
    /// reported in it. A place without an <see cref="Area"/> is the page itself.
    /// </summary>
    public string? Page { get; init; }

    /// <summary>The shared area, unique on its page.</summary>
    public string? Area { get; init; }

    /// <summary>The item, unique in its area, or <see langword="null"/> for a position in the area itself.</summary>
    public string? Item { get; init; }

    /// <summary>
    /// How far into the item, from 0 at its leading edge (the right one in a right-to-left layout) to 1. Without an item, a
    /// coordinate of the area's own content, such as a canvas's.
    /// </summary>
    public double X { get; init; }

    /// <summary>How far into the item, from 0 at its top to 1. Without an item, a coordinate of the area's own content.</summary>
    public double Y { get; init; }

    internal bool IsValid => Area is not null && double.IsFinite(X) && double.IsFinite(Y);

    /// <inheritdoc/>
    public bool Equals(Place other) =>
        Page == other.Page && Area == other.Area && Item == other.Item && X.Equals(other.X) && Y.Equals(other.Y);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Place other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Page, Area, Item, X, Y);

    /// <summary>Whether two places are equal.</summary>
    public static bool operator ==(Place left, Place right) => left.Equals(right);

    /// <summary>Whether two places differ.</summary>
    public static bool operator !=(Place left, Place right) => !left.Equals(right);
}
