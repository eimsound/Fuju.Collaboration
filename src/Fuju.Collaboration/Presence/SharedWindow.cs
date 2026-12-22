namespace Fuju.Collaboration;

/// <summary>
/// One window of the person at this device: what others may know of it, and whom it follows. Following moves this window
/// only. It sends no operation and changes nothing the participants work on.
/// </summary>
public sealed class SharedWindow : Observable, IDisposable
{
    private readonly StateList<SharedArea> _areas = new();
    private string? _page;
    private bool _isPrivate;
    private bool _isBusy;
    private bool _closed;
    private int _reports;
    private bool _isPlaced; // The page is known: it was reported, or following has reached it.
    private Participant? _following;
    private byte _status; // A FollowStatus.
    private Load? _load;

    internal SharedWindow(Participants people)
    {
        People = people;
    }

    /// <summary>
    /// Opens a page for a window that follows someone. It loads the page without changing what is on the screen and returns
    /// the action that then shows it, or <see langword="null"/> if this window cannot go there. The action runs once no
    /// input would be interrupted, and never after the token is cancelled: they went elsewhere, this window stopped
    /// following, or the right to see the page was withdrawn. An exception surfaces like that of any asynchronous handler,
    /// and the window stays where it is. Without an <c>OpenPage</c> the window follows on its own page only.
    /// </summary>
    public Func<string?, CancellationToken, Task<Action?>>? OpenPage { get; set; }

    /// <summary>The page the window is on, or <see langword="null"/> where nothing is open or the application has no pages.</summary>
    public string? Page => Get(ref _page);

    /// <summary>Whether the page is private. Others then learn nothing of this window, not even its page.</summary>
    public bool IsPrivate => Get(ref _isPrivate);

    /// <summary>
    /// Whether a pointer or a key is held or an input method is composing, anywhere in the window. A followed page change
    /// waits for it. Clear it after the release has been handled, so that a click still reaches its control.
    /// </summary>
    public bool IsBusy
    {
        get => Get(ref _isBusy);
        set
        {
            if (Set(ref _isBusy, value))
                People.Changed();
        }
    }

    /// <summary>Whom the window follows, or <see langword="null"/>.</summary>
    public Participant? Following => Get(ref _following);

    /// <summary>How far the window has got with following them.</summary>
    public FollowStatus FollowStatus => (FollowStatus)Get(ref _status);

    internal Participants People { get; }

    /// <summary>What followers are shown. The view of a window that follows somebody itself is not passed on.</summary>
    internal SharedView View
    {
        get
        {
            if (IsPrivate)
                return SharedView.None;
            if (Following is not null)
                return SharedView.Following;
            List<AreaView> areas = [];
            foreach (SharedArea area in _areas)
            {
                if (area.View is { } view && areas.Count < Participants.MaxShared)
                    areas.Add(view with { Area = area.Name });
            }

            return new SharedView(Page) { Areas = areas };
        }
    }

    /// <summary>
    /// Says which page the window is on now, whoever took it there. Say so before reporting what is on the page: this
    /// forgets what was reported for the page before, or while this one was private. A page the window did not follow anyone
    /// to is the person's own choice, so following stops. The first report alone does not stop it, as it says where the
    /// window starts out, unless following has reached a page before that.
    /// </summary>
    /// <param name="page">The page. <see langword="null"/> says that nothing is open, which is not private.</param>
    /// <param name="isPrivate">Whether the page is private. What is set on it meanwhile is not told later either.</param>
    public void SetPage(string? page, bool isPrivate = false)
    {
        if (_closed)
            return;
        _reports++;
        Participants.Untracked(() =>
        {
            // Where the window starts out is nobody's choice.
            if (page != _page && _isPlaced && _following is { } target && !(target.View.State == ViewState.Shown && target.View.Page == page))
                End();
            MoveTo(page, isPrivate);
        });
        People.Changed();
    }

    /// <summary>
    /// Shares a part of the window under a name that is unique on its page. A later area of the same name takes the place of
    /// an earlier one.
    /// </summary>
    /// <param name="area">The name, the same in every window that shows this content.</param>
    public SharedArea Share(string area)
    {
        ArgumentException.ThrowIfNullOrEmpty(area);
        ObjectDisposedException.ThrowIf(_closed, this);
        Unshare(area);
        var shared = new SharedArea(this, area);
        _areas.Add(shared);
        return shared;
    }

    /// <summary>Follows someone in this window, instead of whomever it followed before.</summary>
    /// <param name="participant">Whom to follow. Someone who has left meanwhile is not followed.</param>
    public void Follow(Participant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        ObjectDisposedException.ThrowIf(_closed, this);
        if (participant == People.Local)
            throw new ArgumentException("A window cannot follow its own person.", nameof(participant));
        End();
        if (People.Contains(participant))
        {
            Set(ref _following, participant);
            SetStatus(FollowStatus.Opening);
        }

        People.Changed();
    }

    /// <summary>Stops following. The window stays where it is, and a page that was still opening does not open.</summary>
    public void StopFollowing()
    {
        End();
        People.Changed();
    }

    /// <summary>Closes the window here: it stops following and shares nothing any more.</summary>
    public void Dispose()
    {
        if (_closed)
            return;
        End();
        Unshare(null);
        _closed = true;
        People.Closed(this);
    }

    internal void Operated()
    {
        if (_closed)
            return;
        People.Operated(this);
        End();
        People.Changed();
    }

    internal void Closed(SharedArea area)
    {
        _areas.Remove(area);
        People.Changed();
    }

    private void Unshare(string? area) => Participants.Untracked(() =>
    {
        for (int i = _areas.Count - 1; i >= 0; i--)
        {
            if (area is null || _areas[i].Name == area)
                _areas[i].Dispose();
        }
    });

    internal void AddSelection(ref List<SharedSelection>? selected)
    {
        foreach (SharedArea area in _areas)
        {
            foreach (SharedSelection selection in area.PublicSelection)
            {
                if ((selected ??= []).Count == Participants.MaxShared)
                    return;
                selected.Add(selection with { Page = Page, Area = area.Name });
            }
        }
    }

    internal AreaView? GoalFor(string name)
    {
        if (FollowStatus != FollowStatus.Following || Following is not { } target)
            return null;
        foreach (AreaView area in target.View.AreaArray)
        {
            if (area.Area == name)
                return area;
        }

        return null;
    }

    /// <summary>
    /// Takes the window to where the person it follows is now, or to a halt. Runs after every change: only the newest view
    /// counts, however many went by while a page was loading or a key was held.
    /// </summary>
    internal void Align()
    {
        if (_following is not { } target)
            return;
        if (!People.Contains(target))
        {
            End(); // They left for good.
            People.Changed();
            return;
        }

        SharedView view = target.View;
        if (!target.IsConnected || view.State != ViewState.Shown)
        {
            CallOff();
            SetStatus(!target.IsConnected ? FollowStatus.Disconnected : view.State switch
            {
                ViewState.Unknown => FollowStatus.Opening,
                ViewState.Following => FollowStatus.FollowingOthers,
                _ => FollowStatus.Unavailable,
            });
            return;
        }

        if (view.Page == _page)
        {
            _isPlaced = true;
            CallOff();
            SetStatus(FollowStatus.Following);
            return;
        }

        if (OpenPage is not { } open)
        {
            SetStatus(FollowStatus.Unavailable);
            return;
        }

        // A page that would not open is not tried again until they go elsewhere, unless the right to see it was renewed.
        if (_load is not { } load || load.Page != view.Page || load.Grant != view.Grant)
        {
            CallOff();
            _load = load = new Load(view.Page, view.Grant);
            Open(load, open);
            if (_load != load)
                return; // The application stopped following meanwhile.
        }

        if (load.Show is not { } show)
        {
            SetStatus(load.IsOver ? FollowStatus.Unavailable : FollowStatus.Opening);
        }
        else if (_isBusy)
        {
            SetStatus(FollowStatus.Opening);
        }
        else
        {
            load.Show = null;
            int reports = _reports;
            show();
            if (reports == _reports && !_closed)
                MoveTo(load.Page, isPrivate: false); // The application's own report of it may come a frame later.
            People.Changed();
        }
    }

    private async void Open(Load load, Func<string?, CancellationToken, Task<Action?>> open)
    {
        try
        {
            load.Show = await open(load.Page, load.Cancellation.Token);
        }
        catch (Exception) when (_load != load)
        {
            // Called off: how it ended is of no interest.
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            load.IsOver = true;
            if (_load == load)
                People.Changed();
        }
    }

    private void MoveTo(string? page, bool isPrivate)
    {
        _isPlaced = true;
        bool isAnother = Set(ref _page, page);
        bool isRevealed = Set(ref _isPrivate, isPrivate) && !isPrivate;
        if (!isAnother && !isRevealed)
            return;
        foreach (SharedArea area in _areas)
            area.TurnPage();
    }

    private void End()
    {
        Set(ref _following, null);
        SetStatus(FollowStatus.None);
        CallOff();
    }

    private void CallOff()
    {
        Load? load = _load;
        _load = null;
        if (load is not null && (!load.IsOver || load.Show is not null))
            load.Cancellation.Cancel(); // Not once the page is shown, which may go on using the token.
    }

    private void SetStatus(FollowStatus status) => Set(ref _status, (byte)status);

    /// <summary>One attempt to open a page. Going by the page's name alone would accept what an earlier attempt brings late.</summary>
    private sealed class Load(string? page, long grant)
    {
        public string? Page { get; } = page;

        public long Grant { get; } = grant;

        public CancellationTokenSource Cancellation { get; } = new();

        public Action? Show { get; set; }

        public bool IsOver { get; set; }
    }
}
