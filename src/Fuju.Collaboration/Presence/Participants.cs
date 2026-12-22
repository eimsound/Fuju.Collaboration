using System.Diagnostics;

namespace Fuju.Collaboration;

/// <summary>
/// The people and agents working together: where each of them is, and who follows whom. It needs no session, connection
/// or business object. An application can drive every participant itself, or keep those on other devices up to date
/// through a <see cref="PresenceLink"/>. Being shown here permits nothing.
/// </summary>
/// <remarks>
/// What is read here is tracked, so an interface can bind to it. Like all state it belongs to one thread: the UI thread in
/// an application with windows.
/// </remarks>
public sealed class Participants : Observable
{
    /// <summary>How many selected items, areas or followed people of one participant are passed on.</summary>
    internal const int MaxShared = 256;

    private readonly StateList<Participant> _all = new();
    private readonly StateList<SharedWindow> _windows = new(); // The one operated last comes first.
    private readonly List<PresenceLink> _links = [];
    private readonly Func<string, Place, bool>? _canSee;
    private SharedWindow? _publicWindow;
    private SharedArea? _pointerArea;
    private SharedArea? _activeArea;
    private long _changes;
    private bool _changed;
    private bool _settling;

    /// <summary>Creates an empty set, for a host without a window.</summary>
    /// <param name="canSee">
    /// Decides what a link passes on: whether a participant, given by identifier, may see a place. It is asked for the page
    /// alone first, if that has a name, then for the area or the item on it. An exception counts as a refusal. Without it
    /// everybody sees everything that is shared. Call <see cref="Refresh"/> when an answer changes.
    /// </param>
    public Participants(Func<string, Place, bool>? canSee = null)
    {
        _canSee = canSee;
    }

    /// <summary>Creates a set with the person at this device in it.</summary>
    /// <param name="id">Their identifier, unique among the participants.</param>
    /// <param name="name">Their name.</param>
    /// <param name="canSee">Decides what a link passes on to others when this device is the host. It does not filter what is read here.</param>
    public Participants(string id, string name, Func<string, Place, bool>? canSee = null)
        : this(canSee)
    {
        Local = Add(id, name);
    }

    /// <summary>The person at this device, or <see langword="null"/> on a host without a window.</summary>
    public Participant? Local { get; }

    /// <summary>Everybody, <see cref="Local"/> included.</summary>
    public IReadOnlyList<Participant> All => _all;

    /// <summary>
    /// The window others follow this person in. Without a choice of the application's it is the one in whose shared areas
    /// the person did something last.
    /// </summary>
    public SharedWindow? PublicWindow
    {
        get => Get(ref _publicWindow);
        set
        {
            if (value is not null && !Reactive.Untracked(() => _windows.Contains(value)))
                throw new ArgumentException("Only a window that is open here can be followed.", nameof(value));
            if (Set(ref _publicWindow, value))
                Changed();
        }
    }

    internal StateList<SharedWindow> Windows => _windows;

    /// <summary>The number of the last change that may concern more than one participant.</summary>
    internal long Version { get; private set; }

    /// <summary>The participant with an identifier, or <see langword="null"/>.</summary>
    /// <param name="id">The identifier.</param>
    public Participant? Find(string id)
    {
        foreach (Participant participant in _all)
        {
            if (participant.Id == id)
                return participant;
        }

        return null;
    }

    /// <summary>Adds someone: an agent, or a person on another device.</summary>
    /// <param name="id">Their identifier, unique among the participants. Two devices of one account are two participants.</param>
    /// <param name="name">Their name, as this side vouches for it.</param>
    /// <param name="isAgent">Whether it is an AI agent.</param>
    /// <returns>The participant, for the application to drive or to <see cref="ConnectTo"/>.</returns>
    public Participant Add(string id, string name, bool isAgent = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(name);
        if (Reactive.Untracked(() => Find(id)) is not null)
            throw new ArgumentException("A participant with this identifier is here already.", nameof(id));
        var participant = new Participant(this, id, name, isAgent);
        _all.Add(participant);
        Changed();
        return participant;
    }

    /// <summary>Removes someone who has left for good. Windows that follow them stop. Someone whose connection is down stays.</summary>
    /// <param name="participant">The participant. <see cref="Local"/> cannot be removed.</param>
    public void Remove(Participant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        if (participant == Local)
            throw new ArgumentException("The person at this device cannot be removed.", nameof(participant));
        if (!_all.Remove(participant))
            return;
        participant.TakeDown(); // Whoever still holds on to them shows nothing of them either.
        FindLink(participant)?.Dispose();
        foreach (PresenceLink link in _links)
            link.Forget(participant.Id);
        Changed();
    }

    /// <summary>Adds a window of the person at this device. Every window follows, or does not, on its own.</summary>
    public SharedWindow OpenWindow()
    {
        if (Local is null)
            throw new InvalidOperationException("Only the person at a device has windows. Give Participants their identifier and name.");
        var window = new SharedWindow(this);
        _windows.Add(window);
        Changed();
        return window;
    }

    /// <summary>
    /// The host's end of a connection to a participant. What it hands out is filtered for them, and it takes their word for
    /// nobody but themselves. It takes the place of an earlier link to them.
    /// </summary>
    /// <param name="participant">The participant, whose identity the application has verified.</param>
    public PresenceLink ConnectTo(Participant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        if (participant == Local || !Contains(participant))
            throw new ArgumentException("Only another participant who is here can be connected to.", nameof(participant));
        FindLink(participant)?.Dispose();
        return Connect(new PresenceLink(this, participant));
    }

    /// <summary>
    /// A participant's end of the connection to the host. It hands out what <see cref="Local"/> shares and takes in
    /// everybody else. It takes the place of an earlier link to the host.
    /// </summary>
    public PresenceLink ConnectToHost()
    {
        if (Local is null)
            throw new InvalidOperationException("Only a person at a device connects to a host. Give Participants their identifier and name.");
        FindLink(null)?.Dispose();
        return Connect(new PresenceLink(this, null));
    }

    /// <summary>
    /// Asks <c>canSee</c> again. Call it after every change of what someone may see, also between taking a right away and
    /// giving it back, so that what they began to open before does not open after all.
    /// </summary>
    public void Refresh()
    {
        Untracked(() =>
        {
            foreach (PresenceLink link in _links)
                link.Recheck();
        });
        Changed();
    }

    internal bool Contains(Participant participant) => Reactive.Untracked(() => _all.Contains(participant));

    // The page comes first: whoever may not see it may not learn of anything on it either.
    internal bool CanSee(string viewer, in Place place)
    {
        if (_canSee is null)
            return true;
        try
        {
            return (place.Page is null || _canSee(viewer, new Place(null) { Page = place.Page }))
                && (place.Area is null || _canSee(viewer, place));
        }
        catch (Exception exception)
        {
            // Were it to go on from here, the viewer would keep what they were shown before.
            Report(exception);
            return false;
        }
    }

    // The type alone: the text is the application's and may name what is withheld.
    private static void Report(Exception exception)
    {
        try
        {
            Trace.WriteLine($"Fuju.Collaboration.Participants: canSee failed, so the place is withheld: {exception.GetType()}");
        }
        catch (Exception)
        {
            // A listener that fails does not turn the refusal into anything else.
        }
    }

    /// <summary>
    /// Makes a change that has to look around first. An effect that reports something to the model does not come to depend on
    /// what the model reads on the way, nor on what the application reads when it is told.
    /// </summary>
    internal static void Untracked(Action change) => _ = Reactive.Untracked(() =>
    {
        change();
        return true;
    });

    /// <summary>Brings windows and links up to date with a change. What the application does in between is taken in too.</summary>
    /// <param name="only">The participant whose pointer, selection, view, name or status is all that changed, if it is.</param>
    internal void Changed(Participant? only = null)
    {
        _changes++;
        if (only is null)
            Version = _changes;
        else
            only.Version = _changes;
        _changed = true;
        if (!_settling)
            Untracked(Settle);
    }

    private void Settle()
    {
        _settling = true;
        try
        {
            while (_changed)
            {
                _changed = false;
                for (int i = 0; i < _windows.Count; i++)
                    _windows[i].Align();
            }
        }
        finally
        {
            _settling = false;
            foreach (PresenceLink link in _links.ToArray())
                link.Signal();
        }
    }

    internal void Closed(PresenceLink link)
    {
        _links.Remove(link);
        Untracked(() =>
        {
            foreach (Participant participant in _all)
            {
                if (participant.Link == link)
                    participant.TakeDown();
            }
        });
        Changed();
    }

    /// <summary>Adds someone the host has told of.</summary>
    internal Participant Introduce(string id)
    {
        var participant = new Participant(this, id, "", isAgent: false) { IsIntroduced = true };
        _all.Add(participant);
        return participant;
    }

    /// <summary>The host has named everybody: those only an earlier link knew have left.</summary>
    internal void EndRoster(PresenceLink link)
    {
        for (int i = _all.Count - 1; i >= 0; i--)
        {
            if (_all[i].IsIntroduced && _all[i].Link != link)
                _all.RemoveAt(i);
        }
    }

    internal void Closed(SharedWindow window)
    {
        _windows.Remove(window);
        if (_publicWindow == window)
            Set(ref _publicWindow, null);
        Changed();
    }

    internal void Operated(SharedWindow window) => Untracked(() =>
    {
        int index = _windows.IndexOf(window);
        if (index > 0)
            _windows.Move(index, 0);
    });

    // A person has one mouse and handles one control at a time, whichever window that is in.
    internal void Pointed(SharedArea area) => Set(ref _pointerArea, area);

    internal void Used(SharedArea area) => Set(ref _activeArea, area);

    internal Place? WindowPointer => Get(ref _pointerArea)?.PublicPointer;

    internal Place? WindowActive => Get(ref _activeArea)?.PublicActive;

    internal SharedSelection[] WindowSelection()
    {
        List<SharedSelection>? selected = null;
        foreach (SharedWindow window in _windows)
            window.AddSelection(ref selected);
        return selected is null ? [] : [.. selected];
    }

    internal string[] WindowFollowing()
    {
        List<string>? followed = null;
        foreach (SharedWindow window in _windows)
        {
            if (window.Following is { } target && !(followed ??= []).Contains(target.Id))
                followed.Add(target.Id);
        }

        return followed is null ? [] : [.. followed];
    }

    // Worked out only while someone follows. A private window is not made up for with another one: that would tell.
    internal SharedView WindowView()
    {
        if (!IsFollowed(Local!))
            return default;
        return (PublicWindow ?? _windows[0]).View;
    }

    private bool IsFollowed(Participant participant)
    {
        foreach (Participant other in _all)
        {
            if (other != participant && other.Follows(participant.Id))
                return true;
        }

        return false;
    }

    private PresenceLink Connect(PresenceLink link)
    {
        _links.Add(link);
        link.Peer?.Attach(link);
        Changed();
        return link;
    }

    private PresenceLink? FindLink(Participant? peer)
    {
        foreach (PresenceLink link in _links)
        {
            if (link.Peer == peer)
                return link;
        }

        return null;
    }
}
