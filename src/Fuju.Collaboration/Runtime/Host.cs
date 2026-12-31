using Fuju;

namespace Fuju.Collaboration;

/// <summary>
/// Keeps the shared work and carries out what participants ask for, one operation after another. It shares nothing until
/// the application exposes it, with or without a window.
/// </summary>
/// <remarks>
/// <para>
/// The functions given to <see cref="Expose"/>, to its operations and to <see cref="Open"/>, and the events of the host
/// and of its channels, run one at a time. A host created where there is a <see cref="SynchronizationContext"/>, such as
/// Fuju's UI thread, runs them there; any other host runs them on the thread that brings the work. The host holds no lock
/// meanwhile, so they may take the application's own, and may call the host. What arrives while one of them runs waits
/// for its turn.
/// </para>
/// <para>
/// Every member may be called from any thread.
/// </para>
/// </remarks>
public sealed partial class Host : IAsyncDisposable
{
    private readonly string _contract;
    private readonly int _capacity;
    private readonly int _history;

    // Guards everything below, for short steps only. The functions of the application run outside it, in turns.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Topic> _topics = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedTargets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Member> _members = new(StringComparer.Ordinal);
    private readonly HashSet<Line> _lines = [];
    private bool _disposed;

    /// <summary>Creates a host that shares nothing yet.</summary>
    /// <param name="contract">
    /// Names the operations and formats that both ends agreed on. Only a session made for the same contract may join, so
    /// it changes when they change.
    /// </param>
    /// <param name="capacity">
    /// The message limit for each of a participant's two queues. One holds application messages across all channels
    /// on the connection. The other holds readings, records and replies. Readings that find no room are sent when there is, as
    /// they are then. Records of operations wait too, up to the same number again: a participant who falls further behind
    /// is disconnected rather than left with a gap.
    /// </param>
    /// <param name="history">
    /// How many answers to keep for each participant, for a request that arrives twice or is asked about after a
    /// reconnection. An older request is still recognised, never runs again, and has an unknown outcome.
    /// </param>
    public Host(string contract, int capacity = 256, int history = 256)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(history, 1);
        _contract = contract;
        _capacity = capacity;
        _history = history;
        _context = SynchronizationContext.Current;
        _thread = Environment.CurrentManagedThreadId;
    }

    /// <summary>
    /// Raised when a participant's connection has ended, for whatever reason, once for every <see cref="AcceptAsync"/>
    /// that completed. The participant can return until <see cref="Forget(string)"/>; the application decides what becomes of
    /// their work in the meantime. Disposing the host does not raise it. <see cref="ConnectionEndOf"/> says why it ended.
    /// </summary>
    public event Action<string>? Disconnected;

    /// <summary>
    /// Raised when a function given to the host threw, or a handler of one of its events. The host goes on: a failed
    /// permission counts as refused, a failed reading keeps the last value, and a failed operation is answered as failed,
    /// without the exception's text. Raised as well when a value begins to be longer than a participant's connection
    /// carries, and when a participant is disconnected over a message that cannot be read or has no place. A connection that
    /// breaks is no fault of either side: it is only noted in the trace.
    /// </summary>
    /// <remarks>
    /// Without a handler here the type of the exception and where it was thrown are written to
    /// <see cref="System.Diagnostics.Trace"/>. Its text is not, since it can quote what a participant sent.
    /// </remarks>
    public event Action<Exception>? Faulted;

    /// <summary>Shares an object: a reading, and the operations added to the result.</summary>
    /// <param name="target">
    /// The name participants use for it. A name is used once in the life of the host, even after its object is closed.
    /// </param>
    /// <param name="codec">The format of the reading.</param>
    /// <param name="read">
    /// Reads the current value. Asked after every operation and on every refresh; the value is sent only when its encoded
    /// bytes changed. While all who are connected choose their readings, an operation asks for its own object and for those
    /// that somebody watches.
    /// </param>
    /// <param name="canRead">
    /// Whether a participant may read it now. Call <see cref="Refresh"/> when the answer changes, so that the value is
    /// sent, or taken back, at once.
    /// </param>
    /// <remarks>
    /// A value longer than a participant's connection carries, by its <see cref="IConnection.MaxMessageBytes"/>, is not
    /// available to them, as if they could not read it. They stay connected, and get the next value that fits. Nobody else
    /// is affected, and <see cref="Faulted"/> tells the host.
    /// </remarks>
    /// <exception cref="ArgumentException">The name is or was in use.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public Publication<T> Expose<T>(string target, ICodec<T> codec, Func<T> read, Func<string, bool> canRead)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(canRead);
        var topic = new Topic(target, codec.Format, () => codec.Encode(read()), canRead);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_usedTargets.Add(target))
                throw new ArgumentException("The target's name is, or was, in use. An object that is made again needs a new name.", nameof(target));
            _topics.Add(target, topic);
            _open = null;
        }
        Renew(topic);
        return new Publication<T>(this, topic, read);
    }

    /// <summary>
    /// Reads every object and asks every permission again, and sends what changed. Call it when something other than an
    /// operation changed a value, or who may see or do what. When an operation is running it happens right after it.
    /// </summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed || _refreshing)
                return;
            _refreshing = true;
        }
        Enter(RefreshAll);
    }

    /// <summary>
    /// Why a participant's last connection ended, also while <see cref="Disconnected"/> is raised for it.
    /// <see cref="ConnectionEnd.None"/> while they are connected, and <see cref="ConnectionEnd.Ended"/> for a name that the
    /// host knows no participation by, as after <see cref="Forget"/>.
    /// </summary>
    /// <param name="participant">The name of the participation.</param>
    public ConnectionEnd ConnectionEndOf(string participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        lock (_gate)
            return _members.TryGetValue(participant, out Member? member) ? member.End : ConnectionEnd.Ended;
    }

    /// <summary>
    /// Ends a participation: its connection, its history, and its requests that have not begun to run. A session that tries
    /// to return to it is refused, and the name may join anew. Does nothing for a participant the host does not know.
    /// </summary>
    public void Forget(string participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        Member? member;
        lock (_gate)
        {
            if (_disposed || !_members.Remove(participant, out member))
                return;
            member.IsForgotten = true;
        }
        Enter(() => Leave(member));
    }

    /// <summary>
    /// Ends every connection and closes every object. When it completes, none of the functions given to the host is running
    /// or will run again. Does not wait for the <see cref="SynchronizationContext"/>, which may be gone by then.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Line[] lines;
        Task idle;
        List<Observation> observations = [];
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _turns.Clear();
                foreach (Topic topic in _topics.Values)
                {
                    topic.Closed = true;
                    observations.AddRange(topic.Observations);
                    topic.Observations.Clear();
                }
                foreach (Member member in _members.Values)
                {
                    if (member.Line is { Stage: Stage.Ready })
                        LoseChannels(member.Name);
                    member.Line = null;
                }
                _topics.Clear();
                _members.Clear();
            }
            lines = [.. _lines];
            foreach (Line line in lines)
                line.Stage = Stage.Ended;
            idle = _inTurn ? (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;
        }
        foreach (Observation observation in observations)
            observation.End();
        foreach (Line line in lines)
        {
            line.Link.Close();
            line.Release(new ObjectDisposedException(nameof(Host)));
        }
        foreach (Line line in lines)
            await line.Link.DisposeAsync().ConfigureAwait(false);
        await idle.ConfigureAwait(false);
    }
}
