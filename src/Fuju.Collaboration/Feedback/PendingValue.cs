namespace Fuju.Collaboration;

/// <summary>
/// A value set here and decided by the host. What a person sets is shown at once and submitted; when the host has
/// answered the newest submission and its reading is here, the host's reading is shown again. A control binds to it as
/// to any state: <c>Slider(() =&gt; number.Value, number.Submit)</c>.
/// </summary>
/// <remarks>
/// <para>
/// For setting an absolute value: a number, a switch, a choice. A step ("add 1") is an operation of its own and shows the
/// host's reading, since guessing its sum here would count it twice.
/// </para>
/// <para>
/// Every submission is sent, also one that returns to the value the host still has, so a slider dragged from 0 to 5 and
/// back ends at 0. Only the newest submission is shown and only its answer ends that, in whichever order answers and
/// readings arrive.
/// </para>
/// <para>
/// It knows no session: the application passes how to send, and hands it the readings with <see cref="Load"/> and
/// <see cref="Receive"/>. Like all state it belongs to the UI thread. It belongs to no scope and holds no subscription;
/// what feeds it readings is the application's to stop.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class PendingValue<T> : Observable
{
    private const long NoVersion = long.MinValue;

    private readonly Func<T, Request> _send;
    private readonly HashSet<Request> _unanswered = [];

    // The host's side. Plain fields: only what is shown is tracked, so a reading behind a value set here redraws nothing.
    private T? _reading;
    private long _version = NoVersion;
    private long _required = NoVersion; // The newest version an answer said to wait for.

    // The newest submission. Its value is shown until it is settled, refused or withdrawn.
    private T? _submitted;
    private Request _newest; // Until it is answered.
    private long? _newestRequired; // The version its answer named; null until then.
    private bool _showsSubmitted;

    private T? _value;
    private bool _hasValue;
    private bool _canSubmit;
    private bool _isWaiting;
    private Receipt? _answer;

    /// <summary>Creates a value with no reading yet: <see cref="Load"/> gives it the first.</summary>
    /// <param name="send">
    /// Sends a value to the host and returns the request it became. It may return the request of an earlier value that
    /// has not left yet and that this one replaces. An exception it throws leaves <see cref="Submit"/>, and nothing is
    /// shown or waited for.
    /// </param>
    public PendingValue(Func<T, Request> send)
    {
        ArgumentNullException.ThrowIfNull(send);
        _send = send;
    }

    /// <summary>
    /// What a control shows: the newest value set here until the host has settled it, else the host's reading.
    /// The default value while <see cref="HasValue"/> is false. Tracked.
    /// </summary>
    public T? Value => Get(ref _value);

    /// <summary>Whether there is a reading to show: false before the first and after <see cref="Revoke"/>. Tracked.</summary>
    public bool HasValue => Get(ref _hasValue);

    /// <summary>
    /// Whether a value can be submitted: false without a reading and while disconnected. For <c>.Enabled(...)</c>. Tracked.
    /// </summary>
    public bool CanSubmit => Get(ref _canSubmit);

    /// <summary>Whether a submission has no answer yet, or its answer named a reading that is not here yet. Tracked.</summary>
    public bool IsWaiting => Get(ref _isWaiting);

    /// <summary>
    /// The host's answer to the newest submission: why it was refused, how it failed, or that nobody can tell whether it
    /// was carried out. Null until it arrives and from the next submission on. Tracked.
    /// </summary>
    public Receipt? Answer => Get(ref _answer);

    /// <summary>
    /// Shows a value and sends it. Does nothing while <see cref="CanSubmit"/> is false: a disabled control is only a
    /// hint, which a program and assistive technology can pass by.
    /// </summary>
    public void Submit(T value)
    {
        if (!_canSubmit)
            return;

        Request request = _send(value);
        if (!_hasValue)
            return; // The right to read went while sending: nothing may be shown.

        _submitted = value;
        _newest = request;
        _newestRequired = null;
        _showsSubmitted = _canSubmit; // Not when sending found the connection gone.
        bool isNew = _unanswered.Add(request); // Else it is that of an earlier value, which this one replaces.
        Set(ref _answer, null);
        Update();
        if (isNew)
            RequestAnswer.Follow(request, Conclude);
    }

    /// <summary>
    /// Takes the host's current value, whatever its version, and lets values be submitted: at first, after a reconnection
    /// and when the right to read is back.
    /// </summary>
    /// <param name="version">The version the host registered the value under.</param>
    /// <param name="value">The value.</param>
    public void Load(long version, T value)
    {
        _reading = value;
        _version = version;
        _required = NoVersion; // The host's current value already holds what was answered before.
        Set(ref _hasValue, true);
        Set(ref _canSubmit, true);
        Update();
    }

    /// <summary>
    /// Takes a later reading. One that is not newer is ignored, and so is any before <see cref="Load"/> and after
    /// <see cref="Disconnect"/> or <see cref="Revoke"/>. A reading never submits anything.
    /// </summary>
    /// <param name="version">The version the host registered the value under.</param>
    /// <param name="value">The value.</param>
    public void Receive(long version, T value)
    {
        if (!_canSubmit || version <= _version)
            return;
        _reading = value;
        _version = version;
        Update();
    }

    /// <summary>
    /// The connection is gone: shows the last reading instead of a value the host has not settled, and submits nothing
    /// until <see cref="Load"/>. Requests on their way keep waiting for the answer the session finds for them.
    /// </summary>
    public void Disconnect()
    {
        Set(ref _canSubmit, false);
        _showsSubmitted = false;
        Update();
    }

    /// <summary>
    /// The right to read is gone: takes down the value, the answer and every wait at once. What was submitted may still
    /// be carried out, but answers and readings that arrive late bring nothing back; only <see cref="Load"/> does.
    /// </summary>
    public void Revoke()
    {
        _unanswered.Clear();
        _newest = default;
        _reading = _submitted = default;
        _version = _required = NoVersion;
        _showsSubmitted = false;
        Set(ref _hasValue, false);
        Set(ref _canSubmit, false);
        Set(ref _answer, null);
        Update();
    }

    private void Conclude(Request request, Receipt receipt)
    {
        if (!_unanswered.Remove(request))
            return; // Revoked since.

        if (receipt.RequiredVersion is { } required && required > _required)
            _required = required;
        if (request == _newest)
        {
            _newest = default;
            Set(ref _answer, receipt);
            if (receipt.Outcome == Outcome.Applied)
                _newestRequired = receipt.RequiredVersion ?? NoVersion;
            else
                _showsSubmitted = false; // Not carried out, or not known to be: only the host's reading is certain.
        }

        Update();
    }

    private void Update()
    {
        if (_newestRequired <= _version)
            _showsSubmitted = false;
        Set(ref _value, _showsSubmitted ? _submitted : _reading);
        Set(ref _isWaiting, _unanswered.Count > 0 || _required > _version);
    }
}
