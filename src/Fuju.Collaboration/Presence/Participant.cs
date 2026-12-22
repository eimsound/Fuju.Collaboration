namespace Fuju.Collaboration;

/// <summary>
/// Somebody working together with others: a person at one device, or an AI agent. The application drives what it added
/// itself by setting the properties; a <see cref="PresenceLink"/> sets those of a participant it is connected to.
/// </summary>
public sealed class Participant : Observable
{
    private readonly Participants _people;
    private string _name;
    private string? _status;
    private bool _isAgent;
    private bool _isConnected = true;
    private Place? _pointer;
    private Place? _active;
    private SharedSelection[] _selection = [];
    private string[] _following = [];
    private SharedView _view = SharedView.None;

    internal Participant(Participants people, string id, string name, bool isAgent)
    {
        _people = people;
        Id = id;
        _name = name;
        _isAgent = isAgent;
    }

    /// <summary>The identifier, the same on every device.</summary>
    public string Id { get; }

    /// <summary>The name to show.</summary>
    public string Name
    {
        get => Get(ref _name);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Set(ref _name, value))
                _people.Changed(this);
        }
    }

    /// <summary>Whether this is an AI agent.</summary>
    public bool IsAgent => Get(ref _isAgent);

    /// <summary>
    /// Whether the connection to them is up. Setting it to <see langword="false"/> takes down their pointer, selection and
    /// view. A window that follows them waits, and goes on when they are back.
    /// </summary>
    public bool IsConnected
    {
        get => Get(ref _isConnected);
        set
        {
            if (value == _isConnected)
                return;
            if (value)
                Set(ref _isConnected, true);
            else
                TakeDown();
            _people.Changed();
        }
    }

    /// <summary>The application's own word on what they are doing. Everybody sees it, so it must not name private content.</summary>
    public string? Status
    {
        get => Get(ref _status);
        set
        {
            if (Set(ref _status, value))
                _people.Changed(this);
        }
    }

    /// <summary>
    /// Where their pointer is, or <see langword="null"/> outside every shared area. While the person at this device has
    /// windows, this and the properties below come from those.
    /// </summary>
    public Place? Pointer
    {
        get => IsAtWindow ? _people.WindowPointer : Get(ref _pointer);
        set
        {
            if (Set(ref _pointer, value))
                _people.Changed(this);
        }
    }

    /// <summary>The control they are using, or <see langword="null"/>. An agent points out what it works on this way.</summary>
    public Place? Active
    {
        get => IsAtWindow ? _people.WindowActive : Get(ref _active);
        set
        {
            if (Set(ref _active, value))
                _people.Changed(this);
        }
    }

    /// <summary>What they have selected, text cursors included.</summary>
    public IReadOnlyList<SharedSelection> Selection
    {
        get => IsAtWindow ? _people.WindowSelection() : Get(ref _selection);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Set(ref _selection, Keep(_selection, value)))
                _people.Changed(this);
        }
    }

    /// <summary>
    /// What a window that follows them shows. An agent without a window can declare one. For the person at this device it is
    /// worked out only while someone follows them, and is <see cref="ViewState.Unknown"/> otherwise.
    /// </summary>
    public SharedView View
    {
        get => IsAtWindow ? _people.WindowView() : Get(ref _view);
        set
        {
            if (Set(ref _view, value))
                _people.Changed(this);
        }
    }

    /// <summary>The identifiers of those they follow, in whichever window.</summary>
    public IReadOnlyList<string> Following
    {
        get => IsAtWindow ? _people.WindowFollowing() : Get(ref _following);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Set(ref _following, Keep(_following, value)))
                _people.Changed();
        }
    }

    /// <summary>Those who follow them, each once.</summary>
    public IReadOnlyList<Participant> Followers
    {
        get
        {
            List<Participant> followers = [];
            foreach (Participant other in _people.All)
            {
                if (other != this && other.Follows(Id))
                    followers.Add(other);
            }

            return followers;
        }
    }

    /// <summary>The number of the last change that concerned only them; see <see cref="Participants.Version"/>.</summary>
    internal long Version { get; set; }

    /// <summary>The link that spoke for them last.</summary>
    internal PresenceLink? Link { get; private set; }

    /// <summary>Whether a host's link brought them, rather than the application.</summary>
    internal bool IsIntroduced { get; init; }

    private bool IsAtWindow => _people.Local == this && _people.Windows.Count > 0;

    internal bool Follows(string id)
    {
        foreach (string followed in Following)
        {
            if (followed == id)
                return true;
        }

        return false;
    }

    /// <summary>A link speaks for them from now on. Whether they show a view is not known until it says so.</summary>
    internal void Attach(PresenceLink link)
    {
        if (Link == link)
            return;
        Link = link;
        TakeDown();
        Set(ref _isConnected, true);
    }

    /// <summary>The connection is gone, and with it everything that was only true at the moment.</summary>
    internal void TakeDown()
    {
        Set(ref _isConnected, false);
        Set(ref _pointer, null);
        Set(ref _active, null);
        Set(ref _view, default);
        Set(ref _selection, Keep(_selection, []));
        Set(ref _following, Keep(_following, []));
    }

    /// <summary>Takes in one part of what a link says.</summary>
    /// <param name="update">The update, already checked.</param>
    /// <param name="fromHost">Whether a host says it, who also vouches for the name and knows whether they are connected.</param>
    internal void Apply(in PresenceUpdate update, bool fromHost)
    {
        switch (update.Part)
        {
            case PresencePart.Participant:
                if (fromHost)
                {
                    Set(ref _name, update.Name ?? "");
                    Set(ref _isAgent, update.IsAgent);
                    Set(ref _isConnected, update.IsConnected);
                }

                Set(ref _status, update.Status);
                Set(ref _following, Keep(_following, update.Following ?? []));
                break;
            case PresencePart.Pointer:
                Set(ref _pointer, update.Pointer);
                Set(ref _active, update.Active);
                break;
            case PresencePart.Selection:
                Set(ref _selection, Keep(_selection, update.Selection ?? []));
                break;
            case PresencePart.View:
                Set(ref _view, update.View);
                break;
        }
    }

    /// <summary>A copy of a list, or the array held already if that says the same, so that nobody hears of a change that is none.</summary>
    internal static T[] Keep<T>(T[] current, IReadOnlyList<T> value)
        where T : IEquatable<T>
    {
        T[] copy = [.. value];
        return copy.AsSpan().SequenceEqual(current) ? current : copy;
    }
}
