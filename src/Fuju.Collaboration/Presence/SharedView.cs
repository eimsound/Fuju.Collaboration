namespace Fuju.Collaboration;

/// <summary>What is known of the window someone can be followed in.</summary>
public enum ViewState : byte
{
    /// <summary>Not known: nobody follows them, or their answer is still on its way.</summary>
    Unknown,

    /// <summary>The page and the areas are known.</summary>
    Shown,

    /// <summary>
    /// There is nothing to follow: no window, a private page, or a page the recipient may not see. Which of these it is
    /// stays unsaid.
    /// </summary>
    None,

    /// <summary>The window follows somebody itself, and a followed view is not passed on.</summary>
    Following,
}

/// <summary>What someone's window shows, for those who follow them: a page and the visible part of its shared areas.</summary>
public readonly struct SharedView : IEquatable<SharedView>
{
    private readonly AreaView[]? _areas;

    /// <summary>Shows a page. An agent without a window can declare a view this way.</summary>
    /// <param name="page">The page, or <see langword="null"/> where nothing is open or the application has no pages.</param>
    /// <param name="areas">The visible part of each shared area on it.</param>
    public SharedView(string? page, params ReadOnlySpan<AreaView> areas)
    {
        State = ViewState.Shown;
        Page = page;
        _areas = areas.ToArray();
    }

    /// <summary>There is nothing to follow.</summary>
    public static SharedView None => new() { State = ViewState.None };

    /// <summary>The window follows somebody itself.</summary>
    public static SharedView Following => new() { State = ViewState.Following };

    /// <summary>What is known. Only <see cref="ViewState.Shown"/> has a page and areas.</summary>
    public ViewState State { get; init; }

    /// <summary>The page. <see langword="null"/> is a page like any other: nothing is open there. A private page is <see cref="ViewState.None"/>.</summary>
    public string? Page { get; init; }

    /// <summary>The visible part of each shared area on the page.</summary>
    public IReadOnlyList<AreaView> Areas
    {
        get => _areas ?? [];
        init => _areas = value is null ? null : [.. value]; // A decoder may have found none.
    }

    /// <summary>
    /// Another number each time the page comes into view, and when the right to see it was withdrawn and given back before the
    /// recipient heard of that. What they began to load under another number does not count. A link sets it.
    /// </summary>
    public long Grant { get; init; }

    internal AreaView[] AreaArray => _areas ?? [];

    /// <inheritdoc/>
    public bool Equals(SharedView other) =>
        State == other.State && Page == other.Page && Grant == other.Grant && AreaArray.AsSpan().SequenceEqual(other.AreaArray);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SharedView other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine((int)State, Page, Grant, AreaArray.Length);

    /// <summary>Whether two views are equal.</summary>
    public static bool operator ==(SharedView left, SharedView right) => left.Equals(right);

    /// <summary>Whether two views differ.</summary>
    public static bool operator !=(SharedView left, SharedView right) => !left.Equals(right);
}
