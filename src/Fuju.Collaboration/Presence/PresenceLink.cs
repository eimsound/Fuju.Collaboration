namespace Fuju.Collaboration;

/// <summary>
/// One end of a connection between a host and a participant, as far as presence goes. It sends nothing itself: the
/// application, or a session, carries each <see cref="PresenceUpdate"/> from one end to the other. Make a new pair of links
/// for every connection.
/// </summary>
public sealed class PresenceLink : IDisposable
{
    private const int PartCount = (int)PresencePart.View + 1;

    private readonly Participants _people;
    private readonly Dictionary<string, Told> _told = [];
    private readonly Queue<string> _left = [];
    private readonly HashSet<string> _former = [];
    private readonly Dictionary<string, long[]> _heard = [];
    private long _version;
    private long _rosterVersion;
    private int _next;
    private bool _rosterTold;
    private bool _signalled;
    private bool _closed;

    internal PresenceLink(Participants people, Participant? peer)
    {
        _people = people;
        Peer = peer;
    }

    /// <summary>
    /// There may be something to take. Raised once until <see cref="TryTake"/> has returned <see langword="false"/>; the
    /// updates may be taken later, at the pace of the connection. Take once after connecting too.
    /// </summary>
    public event Action? Ready;

    /// <summary>The participant at the other end, or <see langword="null"/> if that is the host.</summary>
    internal Participant? Peer { get; }

    /// <summary>
    /// Takes the next update for the other end, worked out now, so only the newest state is ever taken however long the last
    /// one ago. What the other end may not see, or a change it may not see, gives none.
    /// </summary>
    /// <param name="update">The update.</param>
    /// <returns><see langword="false"/> if the other end is up to date.</returns>
    public bool TryTake(out PresenceUpdate update)
    {
        PresenceUpdate next = default;
        bool any = !_closed && Reactive.Untracked(() => TakeLeft(out next) || TakeChange(out next) || TakeRoster(out next));
        update = any ? next with { Version = ++_version } : default;
        _signalled &= any;
        return any;
    }

    /// <summary>
    /// Takes in an update from the other end. Ignored are one that arrives after the link was closed, one older than what is
    /// known, one about somebody the other end does not speak for, and one with values no window could have.
    /// </summary>
    /// <param name="update">The update.</param>
    /// <returns>Whether it was taken in.</returns>
    public bool Receive(PresenceUpdate update) => Reactive.Untracked(() => TakeIn(update));

    private bool TakeIn(in PresenceUpdate update)
    {
        if (_closed || update.Participant is not { } id || !IsValid(update))
            return false;
        if (Peer is null ? id == _people.Local!.Id : id != Peer.Id)
            return false;
        if (id.Length == 0)
        {
            if (update.Version <= _rosterVersion)
                return false;
            _rosterVersion = update.Version;
            _people.EndRoster(this);
            _people.Changed();
            return true;
        }

        if (!_heard.TryGetValue(id, out long[]? heard))
            _heard.Add(id, heard = new long[PartCount]);
        if (update.Version <= heard[(int)update.Part])
            return false;
        heard[(int)update.Part] = update.Version;

        Participant? participant = Peer ?? _people.Find(id);
        if (update.HasLeft && Peer is null)
        {
            for (int part = 0; part < heard.Length; part++)
                heard[part] = Math.Max(heard[part], update.Version); // A late part must not bring them back.
            if (participant is not null)
                _people.Remove(participant);
            return true;
        }

        participant ??= _people.Introduce(id);
        // Whom they follow decides which views are wanted, so that is not a change of theirs alone.
        bool isTheirsAlone = participant.Link == this && update.Part != PresencePart.Participant;
        participant.Attach(this);
        participant.Apply(update, fromHost: Peer is null);
        _people.Changed(isTheirsAlone ? participant : null);
        return true;
    }

    /// <summary>
    /// The connection is over. The pointers, selections and views that came through it are taken down at once, and what
    /// still arrives on it is ignored. The participants stay, marked as not connected.
    /// </summary>
    public void Dispose()
    {
        if (_closed)
            return;
        _closed = true;
        _people.Closed(this);
    }

    internal void Signal()
    {
        if (_closed || _signalled)
            return;
        _signalled = true;
        Ready?.Invoke();
    }

    // Asked at the moment rights change: by the time the next update is taken the right may be back, and what the other
    // end began to load under the old one must still not open.
    internal void Recheck()
    {
        if (Peer is null)
            return;
        foreach (Told told in _told.Values)
        {
            SharedView view = told.Parts[(int)PresencePart.View].View;
            if (view.State == ViewState.Shown && !_people.CanSee(Peer.Id, new Place(null) { Page = view.Page }))
                told.Grant = ++_version; // Any number not used before.
        }
    }

    /// <summary>Somebody has left for good, which concerns the other end only if it was told of them.</summary>
    internal void Forget(string id)
    {
        if (!_told.Remove(id))
            return;
        _left.Enqueue(id);
        _former.Add(id);
    }

    private bool TakeLeft(out PresenceUpdate update)
    {
        bool any = _left.TryDequeue(out string? id);
        update = any ? new PresenceUpdate { Participant = id!, HasLeft = true } : default;
        return any;
    }

    // Goes round, person by person and part by part, so that a pointer that never rests keeps nothing else from being taken.
    private bool TakeChange(out PresenceUpdate update)
    {
        IReadOnlyList<Participant> all = _people.All;
        for (int i = 0; i < all.Count; i++)
        {
            int at = (_next + i) % all.Count;
            Participant participant = all[at];
            if (Peer is null ? participant != _people.Local : participant == Peer)
                continue;
            if (!_told.TryGetValue(participant.Id, out Told? told))
                _told.Add(participant.Id, told = Begin(participant.Id));
            long version = Math.Max(_people.Version, participant.Version);
            if (told.Version == version)
                continue;
            for (int j = 0; j < PartCount; j++)
            {
                int part = (told.Next + j) % PartCount; // Who they are comes first.
                update = Describe(participant, (PresencePart)part, told);
                if ((told.Due & (1 << part)) == 0 && IsSame(update, told.Parts[part]))
                    continue;
                SharedView view = update.View, last = told.Parts[part].View;
                if (view.State == ViewState.Shown && (last.State != ViewState.Shown || last.Page != view.Page))
                    update = update with { View = view with { Grant = told.Grant = ++_version } }; // They may never hear of what was between.
                told.Due &= ~(1 << part);
                told.Parts[part] = update;
                told.Next = part + 1;
                _next = at + 1;
                return true;
            }

            told.Version = version;
        }

        update = default;
        return false;
    }

    // Of somebody new the other end shows nothing yet. Of somebody who is back it may still show everything: that they had
    // left may have been replaced on its way by what they are now. So nothing is taken for known, and no load of before counts.
    private Told Begin(string id) =>
        _former.Contains(id) ? new Told { Due = (1 << PartCount) - 1, Grant = ++_version } : new Told();

    private bool TakeRoster(out PresenceUpdate update)
    {
        update = new PresenceUpdate { Participant = "" };
        if (Peer is null || _rosterTold)
            return false;
        _rosterTold = true;
        return true;
    }

    private PresenceUpdate Describe(Participant participant, PresencePart part, Told told)
    {
        var update = new PresenceUpdate { Participant = participant.Id, Part = part };
        return part switch
        {
            PresencePart.Participant => update with
            {
                Name = participant.Name,
                IsAgent = participant.IsAgent,
                IsConnected = participant.IsConnected,
                Status = participant.Status,
                Following = participant.Following,
            },
            PresencePart.Pointer => update with { Pointer = Filter(participant.Pointer), Active = Filter(participant.Active) },
            PresencePart.Selection => update with { Selection = Filter(participant.Selection) },
            _ => update with { View = Filter(participant, told.Grant) },
        };
    }

    private Place? Filter(Place? place) => place is { } known && CanSee(known) ? place : null;

    private IReadOnlyList<SharedSelection> Filter(IReadOnlyList<SharedSelection> selection)
    {
        List<SharedSelection> visible = [];
        foreach (SharedSelection selected in selection)
        {
            if (visible.Count < Participants.MaxShared && CanSee(selected.Place))
                visible.Add(selected);
        }

        return visible;
    }

    // To the host the view goes once anybody follows, to a participant only if they do.
    private SharedView Filter(Participant participant, long grant)
    {
        if (Peer is not null && !Peer.Follows(participant.Id))
            return default;
        SharedView view = participant.View;
        if (view.State != ViewState.Shown)
            return view;
        if (!CanSee(new Place(null) { Page = view.Page }))
            return SharedView.None;
        List<AreaView> areas = [];
        foreach (AreaView area in view.AreaArray)
        {
            if (CanSee(new Place(area.Area, area.Item) { Page = view.Page }))
                areas.Add(area);
        }

        return view with { Areas = areas, Grant = grant };
    }

    private bool CanSee(in Place place) => Peer is null || _people.CanSee(Peer.Id, place);

    private static bool IsSame(in PresenceUpdate left, in PresenceUpdate right) => left.Part switch
    {
        PresencePart.Participant => left.Name == right.Name && left.IsAgent == right.IsAgent
            && left.IsConnected == right.IsConnected && left.Status == right.Status
            && IsSame(left.Following ?? [], right.Following ?? []),
        PresencePart.Pointer => left.Pointer.Equals(right.Pointer) && left.Active.Equals(right.Active),
        PresencePart.Selection => IsSame(left.Selection ?? [], right.Selection ?? []),
        _ => left.View == right.View,
    };

    private static bool IsSame<T>(IReadOnlyList<T> left, IReadOnlyList<T> right)
        where T : IEquatable<T>
    {
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!left[i].Equals(right[i]))
                return false;
        }

        return true;
    }

    // The other end may be anybody's program, and what it says reaches layouts here and at every other participant.
    private static bool IsValid(in PresenceUpdate update)
    {
        if (update.Part > PresencePart.View || update.Pointer is { IsValid: false } || update.Active is { IsValid: false })
            return false;
        if (update.Following is { Count: > Participants.MaxShared }
            || update.Selection is { Count: > Participants.MaxShared }
            || update.View.AreaArray.Length > Participants.MaxShared)
            return false;
        foreach (string followed in update.Following ?? [])
        {
            if (followed is null)
                return false;
        }

        foreach (SharedSelection selection in update.Selection ?? [])
        {
            if (!selection.IsValid)
                return false;
        }

        foreach (AreaView area in update.View.AreaArray)
        {
            if (!area.IsValid)
                return false;
        }

        return true;
    }

    /// <summary>What the other end was told of a participant last.</summary>
    private sealed class Told
    {
        public PresenceUpdate[] Parts { get; } = new PresenceUpdate[PartCount];

        /// <summary>The change up to which all of it is known there.</summary>
        public long Version { get; set; }

        public long Grant { get; set; }

        /// <summary>The parts to take even if they are as at the beginning, a bit for each. Who they are is always one.</summary>
        public int Due { get; set; } = 1 << (int)PresencePart.Participant;

        /// <summary>The part whose turn it is.</summary>
        public int Next { get; set; }
    }
}
