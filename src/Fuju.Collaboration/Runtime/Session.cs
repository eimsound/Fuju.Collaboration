namespace Fuju.Collaboration;

/// <summary>
/// One participation in a host's work: it sends operations and receives results, readings and records. All windows of a
/// participant share one session.
/// </summary>
/// <remarks>
/// <para>
/// An application with windows joins on the UI thread. The session keeps the synchronization context it is joined on: its
/// events are raised there, and <see cref="IsConnected"/> and its <see cref="Reading{T}"/>s change there, as state that views
/// follow. Joined without one, as by an agent or a program without windows, it raises its events on the threads its messages
/// arrive on, one at a time. What it holds can then be read on any thread, and no view follows it.
/// </para>
/// <para>
/// When the connection is lost the last readings stay, nothing can be sent, and requests without an answer wait.
/// <see cref="ReconnectAsync"/> continues the same participation on a new connection: it takes the readings as they are now
/// and asks what became of the waiting requests. Nothing is ever sent a second time.
/// </para>
/// <para>
/// A host that refuses to continue ends the participation. The readings lose their values, then the waiting requests complete
/// as <see cref="Outcome.Unknown"/>. Dispose the session and join anew.
/// </para>
/// </remarks>
public sealed partial class Session : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly string _contract;
    private readonly Signal<bool> _online = new(false);
    private volatile bool _isOnline;
    private readonly Signal<int> _connectionEnd = new((int)ConnectionEnd.None);
    private volatile ConnectionEnd _lastEnd;

    // What the participant may read, as it last arrived. The views show it.
    private Dictionary<string, Stored> _stored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IView>> _views = new(StringComparer.Ordinal);
    private long _stamp;

    // Requests without an answer, lowest number first. A number is used up only when its request is on its way.
    private readonly SortedDictionary<long, Pending> _pending = [];
    private long _number;

    // What the application is told, in order. Filled under the lock, run outside it.
    private readonly Queue<Action> _notices = new();
    private bool _notifying;

    // Why the participation is over; null while it can go on.
    private string? _ended;
    private bool _disposed;

    private Session(string contract, bool onDemand)
    {
        _contract = contract;
        _watched = onDemand ? new(StringComparer.Ordinal) : null;
    }

    /// <summary>The name the host knows this participation by.</summary>
    public string Participant { get; private set; } = "";

    /// <summary>Whether operations can be sent and the readings are up to date. A view that reads it follows it.</summary>
    public bool IsConnected => IsTracked ? _online.Value : _isOnline;

    /// <summary>Why the last connection ended, or <see cref="ConnectionEnd.None"/> while it has not. It is known when
    /// <see cref="Disconnected"/> is raised, and says as well why an attempt to reconnect failed. A view that reads it follows
    /// it.</summary>
    public ConnectionEnd ConnectionEnd => IsTracked ? (ConnectionEnd)_connectionEnd.Value : _lastEnd;

    /// <summary>Raised for every operation the host let this participant know of, its own included, in the host's order.
    /// Those that happen during a disconnection are not made up for: see <see cref="Disconnected"/>.</summary>
    public event Action<OperationRecord>? Recorded;

    /// <summary>Raised with the result of every request, also of one whose result can no longer be known, before its
    /// <see cref="Request.Completion"/> completes. An operation that <see cref="Send{T}"/> refused is reported here too, with
    /// the number zero. Every receipt names the target and the action it is for.</summary>
    public event Action<Receipt>? Completed;

    /// <summary>Raised when an established connection is lost or replaced. It comes after every record of that connection, so
    /// it marks the gap in them. <see cref="ConnectionEnd"/> says why. Disposing the session does not raise it.</summary>
    public event Action? Disconnected;

    /// <summary>Raised when code of the application's threw while the session called it: a handler of an event of the session
    /// or of a <see cref="Reading{T}"/>, or a codec that could not read a value. The session goes on, and everyone else is
    /// still told. Raised as well when the connection was given up over a message that cannot be used.</summary>
    /// <remarks>Without a handler here the type of the exception and where it was thrown are written to
    /// <see cref="System.Diagnostics.Trace"/>, and so is a connection that broke. The exception's text is not, since it can
    /// quote what the host sent.</remarks>
    public event Action<Exception>? Faulted;

    /// <summary>Joins a host.</summary>
    /// <remarks>The host sends everything the participant may read. A session from <see cref="JoinOnDemandAsync"/> is sent only
    /// what it watches.</remarks>
    /// <param name="connection">The connection to the host. The session closes it, also when joining fails.</param>
    /// <param name="contract">The name of the operations and readings both sides were built for. The host refuses another.</param>
    /// <param name="cancellationToken">Gives up joining.</param>
    /// <returns>The session, once all permitted readings that fit the connection have arrived.</returns>
    /// <exception cref="UnauthorizedAccessException">The host refused.</exception>
    /// <exception cref="IOException">The connection ended first. The cause is what it failed with, if it was not closed: an
    /// <see cref="InvalidDataException"/> for a message that cannot be read.</exception>
    public static Task<Session> JoinAsync(IConnection connection, string contract, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrEmpty(contract);
        return new Session(contract, onDemand: false).StartAsync(connection, cancellationToken);
    }

    /// <summary>Continues the participation on a new connection. The one before it is given up first.</summary>
    /// <remarks>Operations can be sent again when the task completes. By then the readings are up to date and every request
    /// that waited has its result.</remarks>
    /// <param name="connection">The connection to the same host. The session closes it, also when this fails.</param>
    /// <param name="cancellationToken">Gives up this attempt.</param>
    /// <exception cref="IOException">The connection ended first. Another attempt can be made with a new one.</exception>
    /// <exception cref="UnauthorizedAccessException">The host refused, and the participation is over. By now the readings have
    /// lost their values, and the requests that waited have completed as <see cref="Outcome.Unknown"/>.</exception>
    public Task ReconnectAsync(IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return OpenAsync(connection, cancellationToken);
    }

    /// <summary>Sends an operation.</summary>
    /// <remarks>It returns at once, so a button can be pressed again before the first press has its result. While the session
    /// is not connected, or has more to send than fits, the operation is refused on the spot and never sent: it uses up no
    /// number, so the request and its receipt have the number zero, and the request is already completed as
    /// <see cref="Outcome.Rejected"/> with the reason.</remarks>
    /// <param name="target">What to operate on.</param>
    /// <param name="action">The operation.</param>
    /// <param name="codec">Writes the argument.</param>
    /// <param name="argument">The argument.</param>
    public Request Send<T>(string target, string action, ICodec<T> codec, T argument)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentNullException.ThrowIfNull(codec);
        byte[] data = codec.Encode(argument);

        string refused;
        lock (_gate)
        {
            if (ActiveLink is not { } link)
            {
                refused = _ended ?? "The session is not connected.";
            }
            else if (link.Post(new Packet(Kind.Invoke, target, action, Id: _number + 1, Detail: codec.Format, Data: data)))
            {
                var pending = new Pending(target, action, NumberOf(target));
                _pending.Add(++_number, pending);
                return new Request(_number, pending.Completion.Task);
            }
            else
            {
                refused = "The connection took no more: the operation is too large, or too many are waiting to be sent.";
            }
        }

        var receipt = new Receipt(0, Outcome.Rejected, Reason: refused) { Target = target, Action = action };
        lock (_gate)
            _notices.Enqueue(() => Raise(Completed, receipt));
        Notify();
        return new Request(0, Task.FromResult(receipt));
    }

    /// <summary>Follows a target. Dispose the reading to stop.</summary>
    /// <remarks>The target need not exist or be readable: the reading has a value whenever there is one. Once the host has
    /// refused to continue the participation there is none.</remarks>
    /// <param name="target">What to read.</param>
    /// <param name="codec">Reads the value. Its format is the one the host publishes the target in.</param>
    /// <exception cref="InvalidOperationException">The host publishes the target in another format. Or the session reads on
    /// demand, and the target is one too many: 4096 can be watched, if their names fit into one message of the
    /// connection.</exception>
    public Reading<T> Watch<T>(string target, ICodec<T> codec)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(codec);
        while (true)
        {
            Stored? stored;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                stored = _stored.GetValueOrDefault(target);
            }

            if (stored is not null && stored.Format != codec.Format)
                throw new InvalidOperationException(Mismatch(target, stored.Format, codec.Format));

            // Reads the value outside the lock, as all code of the application runs, so another one may arrive meanwhile.
            var reading = new Reading<T>(this, target, codec, stored);
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(stored, _stored.GetValueOrDefault(target)))
                    continue;
                reading.Stamp = _stamp;
                if (!_views.TryGetValue(target, out List<IView>? views))
                {
                    Subscribe(target);
                    _views.Add(target, views = []);
                }

                views.Add(reading);
                return reading;
            }
        }
    }

    /// <summary>Leaves. Readings lose their values, then requests without an answer complete as
    /// <see cref="Outcome.Unknown"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Link? link;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            link = _line?.Link;
            End("The session was disposed.");
        }

        Notify();
        if (link is not null)
            await link.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Whether what the session holds is Fuju state. Without a context it changes on threads that state may not be
    /// touched on.</summary>
    internal bool IsTracked => _context is not null;

    internal void Unwatch(IView view)
    {
        lock (_gate)
        {
            if (_views.TryGetValue(view.Target, out List<IView>? views) && views.Remove(view) && views.Count == 0)
            {
                _views.Remove(view.Target);
                Unsubscribe(view.Target);
            }
        }
    }

    internal static string Mismatch(string target, string published, string asked) =>
        $"The host publishes '{target}' as '{published}', not '{asked}'.";

    /// <summary>Calls every handler of an event. One that throws keeps neither the others nor the session from going on.</summary>
    internal void Raise(Action? handlers)
    {
        foreach (Action handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler();
            }
            catch (Exception exception)
            {
                Report(exception);
            }
        }
    }

    /// <summary>Tells the application of an exception from its own code. It never throws. Not to be called under the lock.</summary>
    internal void Report(Exception exception)
    {
        bool told = false;
        foreach (Action<Exception> handler in Delegate.EnumerateInvocationList(Faulted))
        {
            try
            {
                handler(exception);
                told = true;
            }
            catch (Exception second)
            {
                Write(second);
            }
        }

        if (!told)
            Write(exception);
    }

    private static void Write(Exception exception) => FaultTrace.Write("Fuju.Collaboration.Session", exception);

    private void Raise<T>(Action<T>? handlers, T argument)
    {
        foreach (Action<T> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(argument);
            }
            catch (Exception exception)
            {
                Report(exception);
            }
        }
    }

    // Under the lock. The event comes first, so whoever awaited the request finds that it was raised.
    private void Finish(Pending pending, Receipt answer)
    {
        Receipt receipt = answer with { Target = pending.Target, Action = pending.Action };
        _notices.Enqueue(() => Raise(Completed, receipt));
        _notices.Enqueue(() => pending.Completion.TrySetResult(receipt));
    }

    // Shows what arrived together to every view of it before the first of them is told.
    private void Show(Stored[] changes)
    {
        List<IView>? changed = null;
        foreach (Stored stored in changes)
        {
            IView[] views;
            lock (_gate)
                views = _views.TryGetValue(stored.Target, out List<IView>? list) ? list.ToArray() : [];
            foreach (IView view in views)
            {
                try
                {
                    if (view.Show(stored))
                        (changed ??= []).Add(view);
                }
                catch (Exception exception)
                {
                    Report(exception);
                }
            }
        }

        if (changed is null)
            return;
        foreach (IView view in changed)
            view.Raise();
    }

    // Tells the application what is waiting to be told: here if this is its thread and nothing is locked, else soon.
    private void Notify()
    {
        bool isHeld = _gate.IsHeldByCurrentThread;
        if (_context is null && isHeld)
            ThreadPool.UnsafeQueueUserWorkItem(static session => session.Drain(), this, preferLocal: false);
        else if (_context is null || (!isHeld && Environment.CurrentManagedThreadId == _thread))
            Drain();
        else
            _context.Post(static session => ((Session)session!).Drain(), this);
    }

    // The queue stays short: a connection delivers its next message only after the notices of the last one have run.
    private void Drain()
    {
        while (true)
        {
            Action? notice;
            lock (_gate)
            {
                // Without a context several threads can get here, and one at a time keeps the order. With one its thread
                // keeps it, also for a handler that disposes the session and expects that done when the call returns.
                if ((_context is null && _notifying) || !_notices.TryDequeue(out notice))
                    return;
                _notifying = true;
            }

            try
            {
                notice();
            }
            catch (Exception exception)
            {
                Report(exception);
            }
            finally
            {
                lock (_gate)
                    _notifying = false;
            }
        }
    }

    // A request without an answer. What it was for is remembered here: the answer names only its number.
    private sealed class Pending(string target, string action, long subscription)
    {
        public readonly string Target = target;
        public readonly string Action = action;

        // The subscription to the target when the request was sent, as NumberOf gives it.
        public readonly long Subscription = subscription;

        public readonly TaskCompletionSource<Receipt> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>What a <see cref="Reading{T}"/> is to the session.</summary>
    internal interface IView
    {
        string Target { get; }

        /// <summary>Takes what arrived, and returns whether that changed anything.</summary>
        bool Show(Stored stored);

        /// <summary>Tells the application that it changed.</summary>
        void Raise();
    }

    /// <summary>What arrived for a target, or that it went: then <see cref="Data"/> is null.</summary>
    /// <remarks><see cref="Stamp"/> is its place among everything that arrived in this session. A version says less: a target
    /// that comes back can have the version it had.</remarks>
    internal sealed class Stored(string target, long stamp, string format = "", long version = 0, byte[]? data = null)
    {
        public readonly string Target = target;
        public long Stamp = stamp;
        public readonly string Format = format;
        public readonly long Version = version;
        public readonly byte[]? Data = data;

        public bool HasContentOf(Stored other) =>
            Version == other.Version && Format == other.Format && Data.AsSpan().SequenceEqual(other.Data);
    }
}
