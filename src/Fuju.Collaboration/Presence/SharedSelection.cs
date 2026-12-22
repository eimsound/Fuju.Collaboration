namespace Fuju.Collaboration;

/// <summary>An item someone has selected, or a stretch of its text. An empty stretch is a text cursor.</summary>
public readonly struct SharedSelection : IEquatable<SharedSelection>
{
    /// <summary>Selects a whole item.</summary>
    /// <param name="Area">The shared area.</param>
    /// <param name="Item">The item in the area.</param>
    public SharedSelection(string Area, string Item)
        : this(Area, Item, -1, -1)
    {
    }

    /// <summary>Selects text in an item, or places a text cursor when both ends are the same.</summary>
    /// <param name="Area">The shared area.</param>
    /// <param name="Item">The item in the area.</param>
    /// <param name="Anchor">The index in the item's text where the selection began.</param>
    /// <param name="Caret">The index where the text cursor is.</param>
    public SharedSelection(string Area, string Item, int Anchor, int Caret)
    {
        this.Area = Area;
        this.Item = Item;
        this.Anchor = Anchor;
        this.Caret = Caret;
    }

    /// <summary>The page the area is on; see <see cref="Place.Page"/>.</summary>
    public string? Page { get; init; }

    /// <summary>The shared area.</summary>
    public string Area { get; init; }

    /// <summary>The item in the area.</summary>
    public string Item { get; init; }

    /// <summary>The index in the item's text where the selection began, or -1 for a whole item.</summary>
    public int Anchor { get; init; }

    /// <summary>
    /// The index of the text cursor, or -1 for a whole item. The text shown here may be a draft that differs, so an index
    /// can lie beyond its end.
    /// </summary>
    public int Caret { get; init; }

    /// <summary>Whether this is a text cursor or selected text rather than a whole item.</summary>
    public bool IsText => Caret >= 0;

    internal Place Place => new(Area, Item) { Page = Page };

    internal bool IsValid => Area is not null && Item is not null
        && Anchor >= -1 && Caret >= -1 && Anchor < 0 == Caret < 0;

    /// <inheritdoc/>
    public bool Equals(SharedSelection other) =>
        Page == other.Page && Area == other.Area && Item == other.Item && Anchor == other.Anchor && Caret == other.Caret;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SharedSelection other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Page, Area, Item, Anchor, Caret);

    /// <summary>Whether two selections are equal.</summary>
    public static bool operator ==(SharedSelection left, SharedSelection right) => left.Equals(right);

    /// <summary>Whether two selections differ.</summary>
    public static bool operator !=(SharedSelection left, SharedSelection right) => !left.Equals(right);
}
