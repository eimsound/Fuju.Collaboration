namespace Fuju.Collaboration;

/// <summary>
/// One pointer of a person or an agent, and what is selected with it, as one window shows it. It is only a picture: it
/// comes from the application, which has decided that this window may show it, and it gives nobody any right.
/// </summary>
/// <remarks>
/// A mark does not change. To move a pointer, give the <see cref="PointerLayer"/> a new mark with the same
/// <see cref="Key"/>. Someone with two pointers has two marks, each with a key of its own.
/// </remarks>
public sealed class PointerMark
{
    /// <summary>Creates a mark; set <see cref="Tip"/>, <see cref="Selection"/> or both for it to show.</summary>
    /// <param name="key">What tells this pointer from the others, the same from one update to the next.</param>
    /// <param name="name">The name beside the pointer.</param>
    /// <param name="color">The colour of the pointer, its name and its selection.</param>
    public PointerMark(object key, string name, Color color)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(name);
        Key = key;
        Name = name;
        Color = color;
    }

    /// <summary>What tells this pointer from the others: compared with <see cref="object.Equals(object)"/>.</summary>
    public object Key { get; }

    /// <summary>The name beside the pointer.</summary>
    public string Name { get; }

    /// <summary>The colour of the pointer, its name and its selection.</summary>
    public Color Color { get; }

    /// <summary>Where the pointer is, in logical pixels of the window's content; null shows no pointer.</summary>
    public Point? Tip { get; init; }

    /// <summary>
    /// What is selected, in logical pixels of the window's content: a rectangle for each line of a text or for each item.
    /// A rectangle without a width is an insertion point. Do not change the list once a layer has it.
    /// </summary>
    public IReadOnlyList<Rect> Selection
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            field = value;
        }
    } = [];
}
