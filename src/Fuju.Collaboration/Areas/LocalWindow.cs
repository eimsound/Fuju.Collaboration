namespace Fuju.Collaboration;

/// <summary>A top-level window as one set of participants knows it: the model's window, open as long as the real one.</summary>
internal sealed class LocalWindow
{
    private readonly WindowHost _host;
    private readonly Participants _people;
    private readonly Signal<int> _moved = new(0);
    private readonly List<Shown> _shown = [];
    private readonly List<Rect> _now = [];

    private LocalWindow(WindowHost host, Participants people)
    {
        _host = host;
        _people = people;
        Window = people.OpenWindow();
    }

    public SharedWindow Window { get; }

    /// <summary>The window a host belongs to, opened in the model when it is asked for first.</summary>
    public static LocalWindow Of(WindowHost host, Participants people)
    {
        List<LocalWindow> windows = WindowWatch.On(host.TopLevel).Windows;
        foreach (LocalWindow window in windows)
        {
            if (window._people == people)
                return window;
        }

        var opened = new LocalWindow(host.TopLevel, people);
        windows.Add(opened);
        return opened;
    }

    /// <summary>What the others point at and have selected, where it is in this window. A binding makes it again when that moves.</summary>
    public IReadOnlyList<PointerMark> Marks(Func<Participant, Color> color)
    {
        _ = _moved.Value;
        _shown.Clear();
        List<PointerMark> marks = [];
        foreach (Participant other in _people.All)
        {
            if (other == _people.Local)
                continue;
            List<Rect> selection = [];
            Point? tip = Find(other, selection);
            _shown.Add(new Shown(other, tip, selection));
            if (tip is not null || selection.Count > 0)
                marks.Add(new PointerMark(other.Id, other.Name, color(other)) { Tip = tip, Selection = selection });
        }

        return marks;
    }

    /// <summary>Has the marks made again if what they stand at moved in this layout, came into sight or went out of it.</summary>
    public void AfterLayout()
    {
        foreach (Shown shown in _shown)
        {
            _now.Clear();
            if (Find(shown.Who, _now) == shown.Tip && _now.SequenceEqual(shown.Selection))
                continue;
            _shown.Clear(); // Whoever still shows them asks again.
            _moved.Value++;
            Reactive.Flush(); // Before this frame is painted, or they would trail behind what they stand at.
            return;
        }
    }

    /// <summary>Where somebody's pointer is in this window, if it is in sight, and what they have selected or in use.</summary>
    private Point? Find(Participant other, List<Rect> selection)
    {
        if (other.Active is { Area: { } name, Item: { } item } active)
            Add(new SharedSelection(name, item) { Page = active.Page });
        foreach (SharedSelection selected in other.Selection)
            Add(selected);
        return other.Pointer is { } pointer ? AreaOf(pointer)?.Find(pointer) : null;

        void Add(in SharedSelection selected) => AreaOf(selected.Place)?.Find(selected, selection);
    }

    private AreaNode? AreaOf(in Place place)
    {
        if (place.Page != Window.Page)
            return null;
        List<AreaNode> areas = WindowWatch.On(_host).Areas;
        for (int i = areas.Count - 1; i >= 0; i--) // The later one of two with one name, as in the model.
        {
            if (areas[i].IsOpen && areas[i].People == _people && areas[i].Shared?.Name == place.Area)
                return areas[i];
        }

        return null;
    }

    /// <summary>Where somebody's pointer and selections were when the marks were made.</summary>
    private sealed class Shown(Participant who, Point? tip, List<Rect> selection)
    {
        public readonly Participant Who = who;
        public readonly Point? Tip = tip;
        public readonly List<Rect> Selection = selection;
    }
}
