namespace Fuju.Collaboration;

/// <summary>
/// A part of a window the application shares, from <see cref="SharedWindow.Share"/> until it is disposed. Nothing outside
/// such an area is ever passed on, and nothing that is set here while the page is private.
/// </summary>
/// <remarks>
/// When the window changes its page, or its private page turns public, what was set here is forgotten. What is set from then
/// on is kept back until <see cref="View"/> is set as well, be it to <see langword="null"/>. That tells an area the window
/// still shows from one that is about to go with the page before, and has nothing to say on this one. An area that is shared
/// after the change needs nothing of the kind.
/// </remarks>
public sealed class SharedArea : Observable, IDisposable
{
    private readonly SharedWindow _window;
    private Place? _pointer;
    private string? _active;
    private SharedSelection[] _selection = [];
    private AreaView? _view;
    private bool _isHere = true;
    private bool _closed;

    internal SharedArea(SharedWindow window, string name)
    {
        _window = window;
        Name = name;
    }

    /// <summary>The name of the area, the same in every window that shows this content.</summary>
    public string Name { get; }

    /// <summary>The window it is in.</summary>
    public SharedWindow Window => _window;

    /// <summary>
    /// Where the pointer is in the area, or <see langword="null"/> once it has left. Set it again when the content moves
    /// under a pointer that rests. The area and the page are filled in for it, here and below.
    /// </summary>
    public Place? Pointer
    {
        get => Get(ref _pointer);
        set
        {
            if (_closed || !Set(ref _pointer, value))
                return;
            if (value is not null)
                _window.People.Pointed(this);
            _window.People.Changed(_window.People.Local);
        }
    }

    /// <summary>The item with the control in use: held, dragged or typed in. <see langword="null"/> when that is over.</summary>
    public string? Active
    {
        get => Get(ref _active);
        set
        {
            if (_closed || !Set(ref _active, value))
                return;
            if (value is not null)
                _window.People.Used(this);
            _window.People.Changed(_window.People.Local);
        }
    }

    /// <summary>What is selected in the area, text cursors included.</summary>
    public IReadOnlyList<SharedSelection> Selection
    {
        get => Get(ref _selection);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!_closed && Set(ref _selection, Participant.Keep(_selection, value)))
                _window.People.Changed(_window.People.Local);
        }
    }

    /// <summary>What the window shows of the area, whoever scrolled it there, or <see langword="null"/> before it is laid out.</summary>
    public AreaView? View
    {
        get => Get(ref _view);
        set
        {
            if (_closed)
                return;
            bool isBack = !_isHere;
            IsHere = true;
            if (Set(ref _view, value) || isBack)
                _window.People.Changed(_window.People.Local);
        }
    }

    /// <summary>
    /// What the window should show of the area to be with the person it follows, or <see langword="null"/> to leave it alone.
    /// The interface scrolls there without calling <see cref="Operated"/>, and stays where it is if the item is not here.
    /// </summary>
    public AreaView? Goal => _window.GoalFor(Name);

    /// <summary>
    /// The person did something in the area or in a popup opened from it: pressed, scrolled, pinched, typed, dropped
    /// something or used assistive technology. Following stops, and this becomes the window they were last at. Moving the
    /// pointer or scrolling by the program does not count. It may be called after the area is gone, for a popup that is not.
    /// </summary>
    public void Operated() => _window.Operated();

    /// <summary>Stops sharing the area.</summary>
    public void Dispose()
    {
        if (_closed)
            return;
        Clear();
        _closed = true;
        _window.Closed(this);
    }

    internal Place? PublicPointer =>
        IsPublic && Pointer is { } pointer ? pointer with { Page = _window.Page, Area = Name } : null;

    internal Place? PublicActive => IsPublic && Active is { } item ? new Place(Name, item) { Page = _window.Page } : null;

    internal IReadOnlyList<SharedSelection> PublicSelection => IsPublic ? Selection : [];

    /// <summary>Whether the area is known to be on the page the window is on.</summary>
    private bool IsHere
    {
        get => Get(ref _isHere);
        set => Set(ref _isHere, value);
    }

    private bool IsPublic => IsHere && !_window.IsPrivate;

    /// <summary>The window is on another page, or on a public one that was private: nothing from before may be told there.</summary>
    internal void TurnPage()
    {
        Clear();
        IsHere = false;
    }

    private void Clear()
    {
        Set(ref _pointer, null);
        Set(ref _active, null);
        Set(ref _view, null);
        Set(ref _selection, Participant.Keep(_selection, []));
    }
}
