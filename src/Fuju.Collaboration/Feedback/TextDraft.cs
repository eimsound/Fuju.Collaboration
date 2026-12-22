namespace Fuju.Collaboration;

/// <summary>
/// A short text a person edits here and submits when it is ready: a name, a title. The field edits
/// <see cref="Text"/>, which nobody else's change touches, and a submission names the version of the host's text the
/// draft was started from, so that the host can tell when somebody has changed it since:
/// <c>TextField(() =&gt; name.Text, v =&gt; name.Text = v).OnFocusChanged(on =&gt; name.IsEditing = on)</c>.
/// </summary>
/// <remarks>
/// <para>
/// A text without changes of its own follows the host's readings, except while the person is in the field
/// (<see cref="IsEditing"/>). One with changes stays as it is until the host has applied it or the person drops it with
/// <see cref="Discard"/>: a refusal, a failure and an unknown result keep it too.
/// </para>
/// <para>
/// One submission is on its way at a time. When it has been applied, what was typed meanwhile is a draft started from
/// the text that was sent, in the version the answer names. It is never started from a newer reading by itself: that
/// may hold somebody else's change, which the next submission would then replace unseen.
/// </para>
/// <para>
/// It knows no session: the application passes how to send, and hands it the readings with <see cref="Load"/> and
/// <see cref="Receive"/>. Like all state it belongs to the UI thread. Several people writing in one long text at the
/// same time need a document of their own.
/// </para>
/// </remarks>
public sealed class TextDraft : Observable
{
    private readonly Func<string, long, Request> _send;

    // The host's text the draft was started from, which an answer can take further than the readings, and the reading.
    private string _basis = "";
    private long _basisVersion;
    private string _latest = "";
    private long _latestVersion;

    private (Request Request, string Text)? _sent; // The submission without an answer.
    private bool _isConnected;

    private string _text = "";
    private bool _isEditing;
    private bool _hasValue;
    private bool _hasChanges;
    private bool _hasConflict;
    private bool _canSubmit;
    private bool _isWaiting;
    private Receipt? _answer;

    /// <summary>Creates a draft with nothing to edit yet: <see cref="Load"/> gives it the host's text.</summary>
    /// <param name="send">
    /// Sends the text with the version it was started from, and returns the request it became. The host decides what a
    /// version that is no longer the newest means: refuse, merge or replace. An exception it throws leaves
    /// <see cref="Submit"/>, and nothing is waited for.
    /// </param>
    public TextDraft(Func<string, long, Request> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        _send = send;
    }

    /// <summary>
    /// The text the field edits. Setting it is the person's edit; it is ignored while <see cref="HasValue"/> is false.
    /// Tracked.
    /// </summary>
    public string Text
    {
        get => Get(ref _text);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_hasValue && Set(ref _text, value))
                Update();
        }
    }

    /// <summary>
    /// Whether the person is in the field, for the field's <c>OnFocusChanged</c> to set. The text is then left alone even
    /// without changes: replacing it would take away the caret and what an input method is composing, and what is typed
    /// next would count as an edit of a text the person never saw. When it ends, a text without changes follows the host
    /// again. Tracked.
    /// </summary>
    public bool IsEditing
    {
        get => Get(ref _isEditing);
        set
        {
            if (Set(ref _isEditing, value))
                Settle();
        }
    }

    /// <summary>The host's text in the newest reading, to show beside a draft that conflicts with it. Tracked.</summary>
    public string Latest => Get(ref _latest);

    /// <summary>Whether there is a text to edit: false before the first and after <see cref="Revoke"/>. Tracked.</summary>
    public bool HasValue => Get(ref _hasValue);

    /// <summary>
    /// Whether the person has changed the text to something the host is not known to hold. Tracked.
    /// </summary>
    public bool HasChanges => Get(ref _hasChanges);

    /// <summary>
    /// Whether the host's text has changed since the draft was started, to something else than the field shows. The person
    /// can look at <see cref="Latest"/>, then <see cref="Discard"/> the draft or, where the application lets them,
    /// <see cref="Rebase"/> it. False while a submission has no answer: the change may be its own. Tracked.
    /// </summary>
    public bool HasConflict => Get(ref _hasConflict);

    /// <summary>
    /// Whether <see cref="Submit"/> sends something: there are changes, no submission is without an answer, and the
    /// connection is there. For <c>.Enabled(...)</c>. Tracked.
    /// </summary>
    public bool CanSubmit => Get(ref _canSubmit);

    /// <summary>Whether the submission has no answer yet, or its answer named a reading that is not here yet. Tracked.</summary>
    public bool IsWaiting => Get(ref _isWaiting);

    /// <summary>
    /// The host's answer to the last submission: why it was refused, how it failed, or that nobody can tell whether it
    /// was carried out. Null until it arrives, and again from the next submission or <see cref="Discard"/> on. Tracked.
    /// </summary>
    public Receipt? Answer => Get(ref _answer);

    /// <summary>Sends the draft. Does nothing while <see cref="CanSubmit"/> is false. Nothing is ever sent by itself.</summary>
    public void Submit()
    {
        if (!_canSubmit)
            return;

        string text = _text;
        Request request = _send(text, _basisVersion);
        if (!_hasValue)
            return; // The right to read went while sending.

        _sent = (request, text);
        Set(ref _answer, null);
        Update();
        RequestAnswer.Follow(request, Conclude);
    }

    /// <summary>Drops the changes: the field shows the host's newest text. Not while a submission has no answer.</summary>
    public void Discard()
    {
        if (_sent is not null)
            return;
        if (_latestVersion >= _basisVersion)
            StartFromLatest();
        Set(ref _text, _basis);
        Set(ref _answer, null);
        Update();
    }

    /// <summary>
    /// Keeps the changes and starts them from <see cref="Latest"/>, for a person who has seen it and still wants theirs:
    /// the next submission names its version and so may replace it. Whether to offer this is the application's choice.
    /// Not while a submission has no answer.
    /// </summary>
    public void Rebase()
    {
        if (_sent is not null || _latestVersion < _basisVersion)
            return;
        StartFromLatest();
        Update();
    }

    /// <summary>
    /// Takes the host's current text, whatever its version, and lets the draft be submitted: at first, after a
    /// reconnection and when the right to read is back. Changes made meanwhile stay.
    /// </summary>
    /// <param name="version">The version the host registered the text under.</param>
    /// <param name="text">The text.</param>
    public void Load(long version, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!_hasValue)
        {
            _basis = text;
            Set(ref _text, text);
        }

        // A draft started from another text was started before this one, also when the host has begun to count anew.
        _basisVersion = text == _basis ? version : Math.Min(_basisVersion, version - 1);
        Set(ref _latest, text);
        _latestVersion = version;
        _isConnected = true;
        Set(ref _hasValue, true);
        Settle();
    }

    /// <summary>
    /// Takes a later reading. One that is not newer is ignored, and so is any before <see cref="Load"/> and after
    /// <see cref="Disconnect"/> or <see cref="Revoke"/>.
    /// </summary>
    /// <param name="version">The version the host registered the text under.</param>
    /// <param name="text">The text.</param>
    public void Receive(long version, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!_isConnected || version <= _latestVersion)
            return;
        Set(ref _latest, text);
        _latestVersion = version;
        Settle();
    }

    /// <summary>
    /// The connection is gone: the draft stays and can be edited, and nothing is submitted until <see cref="Load"/>. A
    /// submission on its way keeps waiting for the answer the session finds for it.
    /// </summary>
    public void Disconnect()
    {
        _isConnected = false;
        Update();
    }

    /// <summary>
    /// The right to read is gone: takes down the host's text, the draft made from it, the answer and the wait at once.
    /// What was submitted may still be carried out, but answers and readings that arrive late bring nothing back; only
    /// <see cref="Load"/> does.
    /// </summary>
    public void Revoke()
    {
        _sent = null;
        _isConnected = false;
        _basis = "";
        _basisVersion = _latestVersion = 0;
        Set(ref _latest, "");
        Set(ref _text, "");
        Set(ref _hasValue, false);
        Set(ref _answer, null);
        Update();
    }

    private void Conclude(Request request, Receipt receipt)
    {
        if (_sent is not { } sent || sent.Request != request)
            return; // Revoked since.

        _sent = null;
        Set(ref _answer, receipt);
        if (receipt.Outcome == Outcome.Applied)
        {
            // The host holds what was sent, not what was typed since.
            _basis = sent.Text;
            if (receipt.RequiredVersion is { } version)
                _basisVersion = version;
            else if (_latestVersion == _basisVersion)
                Set(ref _latest, sent.Text); // No version named and no reading since: this is the newest that is known.
        }

        Settle();
    }

    /// <summary>
    /// Brings a text without changes to the host's newest, once nobody is in the field and no submission is on its way.
    /// Otherwise takes only the version along, while the host's text is still the one the draft was started from.
    /// </summary>
    private void Settle()
    {
        if (_latestVersion >= _basisVersion)
        {
            bool follows = _sent is null && !_isEditing && (_text == _basis || _text == _latest);
            if (follows)
                Set(ref _text, _latest);
            if (follows || _latest == _basis)
                StartFromLatest();
        }

        Update();
    }

    private void StartFromLatest()
    {
        _basis = _latest;
        _basisVersion = _latestVersion;
    }

    private void Update()
    {
        bool behind = _latestVersion < _basisVersion; // An answer came before its reading: the latest text is an old one.
        Set(ref _hasChanges, _text != _basis && (behind || _text != _latest));
        Set(ref _hasConflict, _sent is null && _latestVersion > _basisVersion && _text != _latest);
        Set(ref _canSubmit, _hasChanges && _sent is null && _isConnected);
        Set(ref _isWaiting, _sent is not null || behind);
    }
}
