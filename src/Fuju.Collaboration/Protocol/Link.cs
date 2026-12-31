namespace Fuju.Collaboration;

/// <summary>
/// The packets of one connection. They go out in the order in which they were posted, from a backlog with a limit, and
/// what arrives is handed over one packet at a time.
/// </summary>
/// <remarks>
/// <para>
/// There is one exception to the order. The messages of the application can be long and many, so the link's own packets
/// (operations, replies, readings) go ahead of those that wait, and between the pieces of a long one, until they have had
/// as many bytes. Either sort keeps its own order. No message goes ahead of what was posted before it, and what begins or
/// ends a subscription does not go ahead of a message of the same channel.
/// </para>
/// <para>
/// Every member may be called from any thread, also with a lock of the caller's held. None waits for the connection, and
/// no callback runs inside a call: they run on the thread pool, while the link holds no lock.
/// </para>
/// <para>
/// The link owns the connection and disposes of it when it closes: because <see cref="Close"/> was called, because the
/// other side left, or because of a message that is not a packet or a handler that threw.
/// </para>
/// </remarks>
internal sealed class Link : IAsyncDisposable
{
    // A closing link gives up what it could not finish within this time. Ours: long enough for a refusal to leave over a
    // slow network, short enough that an application that ends does not seem to hang on a participant who stopped reading.
    private const int GraceMilliseconds = 2000;

    // The backlog's limit in bytes, in messages of the greatest length the connection takes.
    private const int LongestMessages = 4;

    private readonly IConnection _connection;
    private readonly int _capacity;
    private readonly int _maxMessageBytes;
    private readonly Func<Packet, ValueTask> _receive;
    private readonly Action _closed;
    private readonly Action? _writable;

    private readonly Lock _gate = new();
    private readonly Lane _own = new();
    private readonly Lane _application = new();
    private readonly Dictionary<(int Kind, string Target, string Name, string Actor, long Id), LinkedListNode<Entry>> _latest = [];
    private readonly CancellationTokenSource _deadline = new();
    private readonly TaskCompletionSource _closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _idle;
    private long _turn;
    private bool _wantsRoom;
    private bool _started;
    private bool _refusing;
    private ConnectionEnd _end;
    private Exception? _fault;

    // The application's packet of which some pieces are sent.
    private LinkedListNode<Entry>? _begun;
    private PacketCutter? _cutter;

    // How many bytes of the link's own packets may still go ahead of the application's next packet or piece: of all, and of
    // those no longer than a piece. Less than nothing is what they have had too much.
    private long _ahead;
    private long _shortAhead;

    /// <param name="connection">Belongs to the link from now on.</param>
    /// <param name="capacity">
    /// How many packets may be accepted and not yet taken over by the connection. Together they are also limited to the
    /// bytes of four messages of the connection's greatest length. Both limits hold for the application's messages and for
    /// the link's own packets apart, so that a backlog of the first leaves room for the second.
    /// </param>
    /// <param name="receive">Takes a packet that arrived. The next one waits until it has completed.</param>
    /// <param name="closed">
    /// Called once, after the connection was disposed of. No packet is handed over from then on, though a
    /// <paramref name="receive"/> that was under way when <see cref="Close"/> was called may still be finishing.
    /// </param>
    /// <param name="writable">
    /// Called when room was made after <see cref="Post(Packet, bool)"/> had refused a packet for want of it, once for all
    /// such refusals before it. The packet may still not fit: it is refused again then, and the call comes again. A call
    /// may also come late, when the room is taken or the link has closed.
    /// </param>
    internal Link(IConnection connection, int capacity, Func<Packet, ValueTask> receive, Action closed, Action? writable = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _connection = connection;
        _capacity = capacity;
        _maxMessageBytes = connection.MaxMessageBytes;
        _receive = receive;
        _closed = closed;
        _writable = writable;
    }

    /// <summary>Why the link closed. It is known when the callback for the end is called.</summary>
    internal ConnectionEnd End
    {
        get
        {
            lock (_gate)
                return _end;
        }
    }

    /// <summary>
    /// The exception behind <see cref="End"/>, if there was one. Its text can quote what the other side sent.
    /// </summary>
    internal Exception? Fault
    {
        get
        {
            lock (_gate)
                return _fault;
        }
    }

    /// <summary>Begins to send and to receive. What was posted before is sent first.</summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
        }

        // The callbacks do not inherit the execution context of whoever happened to open the connection.
        ThreadPool.UnsafeQueueUserWorkItem(static link => _ = link.RunAsync(), this, preferLocal: false);
    }

    /// <summary>
    /// Accepts a packet for sending. False when it is longer than the connection's messages may be, when the backlog is
    /// full, or when the link is closing: the packet will not be sent, and what that means is the caller's to decide.
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <param name="latest">
    /// The packet supersedes the one with the same kind, target, name, actor and id that was posted this way and still
    /// waits. It takes over that one's place, so a value that changes faster than the connection carries it still gets its
    /// turn, and the replies behind it are not held up.
    /// </param>
    internal bool Post(Packet packet, bool latest = false) => Post(packet, latest, out _);

    /// <inheritdoc cref="Post(Packet, bool)"/>
    /// <param name="packet">The packet.</param>
    /// <param name="latest">The packet supersedes the one like it that was posted this way and still waits.</param>
    /// <param name="replaced">
    /// The packet was accepted in the place of one that waited, which is not sent. No more packets wait than before.
    /// </param>
    internal bool Post(Packet packet, bool latest, out bool replaced)
    {
        replaced = false;
        long size = PacketFormat.Measure(packet);
        if (size > _maxMessageBytes)
            return false;
        lock (_gate)
        {
            if (_refusing)
                return false;

            // The end of a target takes the readings that wait with it. They are not to be shown any more, and if the target
            // comes back, its next reading must not take over a place ahead of the end.
            if (packet.Kind == Kind.Removed)
                Discard(waiting => waiting.Kind == Kind.Reading && waiting.Target == packet.Target);

            LinkedListNode<Entry>? earlier = null;
            if (latest)
                _latest.TryGetValue(KeyOf(packet), out earlier);
            Lane lane = earlier?.Value.Lane ?? (IsOfApplication(packet) ? _application : _own);
            int count = earlier is null ? lane.Count + 1 : lane.Count;
            long bytes = lane.Bytes + size - (earlier?.Value.Size ?? 0);
            if (count > _capacity || bytes > (long)_maxMessageBytes * LongestMessages)
            {
                _wantsRoom = true;
                return false;
            }

            lane.Count = count;
            lane.Bytes = bytes;
            if (earlier is not null)
            {
                bool smaller = size < earlier.Value.Size;
                earlier.Value = new Entry(packet, (int)size, latest, earlier.Value.Turn, lane);
                if (smaller)
                    TellOfRoom();
                replaced = true;
                return true;
            }

            LinkedListNode<Entry> node = lane.Waiting.AddLast(new Entry(packet, (int)size, latest, ++_turn, lane));
            if (latest)
                _latest.Add(KeyOf(packet), node);
            _idle?.TrySetResult();
            _idle = null;
            return true;
        }
    }

    /// <summary>
    /// How many messages of a subscription wait. The one that the connection has been given, or a part of it, is not among
    /// them.
    /// </summary>
    internal int CountMessages(long subscription)
    {
        lock (_gate)
        {
            int count = 0;
            for (LinkedListNode<Entry>? node = _application.Waiting.First; node is not null; node = node.Next)
            {
                if (node != _begun && node.Value.Packet.Kind == Kind.Message && node.Value.Packet.Id == subscription)
                    count++;
            }

            return count;
        }
    }

    /// <summary>
    /// Takes back every packet that matches and still waits. One that the connection has been given cannot be taken back.
    /// Of one that goes out in pieces, those that are left are not sent, and the other side never sees it.
    /// </summary>
    /// <param name="match">Runs under the link's lock: it only looks at the packet.</param>
    internal void Discard(Func<Packet, bool> match)
    {
        lock (_gate)
        {
            Discard(_own, match);
            Discard(_application, match);
        }
    }

    private void Discard(Lane lane, Func<Packet, bool> match)
    {
        for (LinkedListNode<Entry>? node = lane.Waiting.First; node is not null;)
        {
            LinkedListNode<Entry>? next = node.Next;
            Entry entry = node.Value;
            if (match(entry.Packet))
            {
                Unlink(node);
                Forget(entry);
            }

            node = next;
        }
    }

    /// <summary>
    /// Changes the link's own packets that still wait, each in its place. One that the connection has been given stays as
    /// it was.
    /// </summary>
    /// <param name="revise">
    /// Returns the same packet to leave it, or one of the same kind about the same that is no longer. Runs under the link's
    /// lock: it only looks at the packet.
    /// </param>
    internal void Revise(Func<Packet, Packet> revise)
    {
        lock (_gate)
        {
            for (LinkedListNode<Entry>? node = _own.Waiting.First; node is not null; node = node.Next)
            {
                Entry entry = node.Value;
                Packet packet = revise(entry.Packet);
                if (ReferenceEquals(packet, entry.Packet))
                    continue;
                int size = (int)PacketFormat.Measure(packet);
                node.Value = new Entry(packet, size, entry.Latest, entry.Turn, entry.Lane);
                entry.Lane.Bytes += size - entry.Size;
                if (size < entry.Size)
                    TellOfRoom();
            }
        }
    }

    /// <summary>
    /// Ends the link without waiting for the end. Nothing more is accepted, and no further packet is handed over. What
    /// was accepted before is still sent, for two seconds at the most, so that a refusal reaches the other side. Then the
    /// connection is disposed of. Calling it again does nothing.
    /// </summary>
    internal void Close()
    {
        Refuse();
        _closing.TrySetResult();
        Start();
    }

    /// <summary>Closes the link and completes once the connection was disposed of and the callback for it has returned.</summary>
    public ValueTask DisposeAsync()
    {
        Close();
        return new ValueTask(_released.Task);
    }

    private async Task RunAsync()
    {
        Task receiving = ReceiveAllAsync();
        Task<Exception?> sending = SendAllAsync();
        try
        {
            // Sending ends when Close has let the backlog go out, or when it fails. In the second case the other side may
            // have left, and what it said before (why it refused, for one) is still handed over.
            if (await Task.WhenAny(receiving, sending).WaitAsync(_deadline.Token).ConfigureAwait(false) == sending)
            {
                Refuse();
                await Task.WhenAny(receiving, _closing.Task).WaitAsync(_deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The connection is stuck. Disposing of it ends what is still under way.
        }

        // A send also fails when the other side has closed the connection. What the receiving end said of it comes first.
        if (sending is { IsCompletedSuccessfully: true, Result: { } failure })
            Settle(ConnectionEnd.Broken, failure);
        Settle(ConnectionEnd.Left);
        Close();
        Discard(static _ => true);
        try
        {
            await _connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(GraceMilliseconds)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // It failed to close, or it does not come back. There is nothing more to do for it.
        }

        try
        {
            _closed();
        }
        finally
        {
            _released.SetResult();
        }
    }

    // The first reason counts. Once the owner has closed the link, whatever fails is a consequence of that.
    private void Settle(ConnectionEnd end, Exception? fault = null)
    {
        lock (_gate)
        {
            if (_end != ConnectionEnd.None)
                return;
            (_end, _fault) = _closing.Task.IsCompleted ? (ConnectionEnd.Left, null) : (end, fault);
        }
    }

    // Returns what the sending failed with, or null when Close has let the backlog go out.
    private async Task<Exception?> SendAllAsync()
    {
        try
        {
            while (true)
            {
                Entry entry = default;
                PacketCutter? cutter = null;
                bool ends = true;
                Task? idle = null;
                lock (_gate)
                {
                    if (Next() is { } next)
                    {
                        entry = next.Value;
                        if (entry.Lane == _application)
                        {
                            cutter = entry.Size > PacketCutter.PieceBytes ? Begin(next) : null;
                            ends = cutter?.IsAtLast ?? true;
                            int bytes = cutter?.NextBytes ?? entry.Size;
                            _ahead = Math.Min(_ahead, 0) + bytes;
                            _shortAhead = Math.Min(_shortAhead, 0) + bytes;
                        }

                        if (ends)
                            Unlink(next);
                    }
                    else if (_refusing)
                    {
                        return null;
                    }
                    else
                    {
                        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        idle = _idle.Task;
                    }
                }

                if (idle is not null)
                {
                    await idle.ConfigureAwait(false);
                    continue;
                }

                byte[] message = cutter?.Next() ?? PacketFormat.Write(entry.Packet);
                await _connection.SendAsync(message, _deadline.Token).ConfigureAwait(false);
                if (!ends)
                    continue;
                lock (_gate)
                    Forget(entry);
            }
        }
        catch (Exception exception)
        {
            // The connection failed or the time was up. RunAsync closes the link.
            return exception;
        }
    }

    // However it returns, it has settled why. RunAsync closes the link.
    private async Task ReceiveAllAsync()
    {
        ConnectionEnd failure = ConnectionEnd.Broken;
        try
        {
            var joiner = new PacketJoiner(_maxMessageBytes);
            while (await _connection.ReceiveAsync(_deadline.Token).ConfigureAwait(false) is { } message)
            {
                // After Close, messages are taken only to let the other side go on while the backlog goes out.
                if (_closing.Task.IsCompleted)
                    continue;
                failure = ConnectionEnd.BadMessage;
                if (message.Length > _maxMessageBytes)
                    throw new InvalidDataException("The message is longer than the connection carries.");
                Packet? packet = PacketJoiner.IsPiece(message.Span) ? joiner.Add(message.Span) : PacketFormat.Read(message.Span);
                failure = ConnectionEnd.Failed;
                if (packet is not null)
                    await _receive(packet).ConfigureAwait(false);
                failure = ConnectionEnd.Broken;
            }

            Settle(ConnectionEnd.Closed);
        }
        catch (Exception exception)
        {
            // A connection that refuses a message says so by the cause of its exception. One that is given up because a send
            // failed has nothing to say: the send has.
            if (failure == ConnectionEnd.Broken && exception is IOException { InnerException: InvalidDataException })
                failure = ConnectionEnd.BadMessage;
            if (exception is not OperationCanceledException || !_deadline.IsCancellationRequested)
                Settle(failure, exception);
        }
    }

    // From here on nothing is accepted, and the closing has begun to run out of time.
    private void Refuse()
    {
        lock (_gate)
        {
            if (_refusing)
                return;
            _refusing = true;
            _idle?.TrySetResult();
            _idle = null;
            _deadline.CancelAfter(GraceMilliseconds);
        }
    }

    // What goes out next, a packet or a piece of one. For every byte the application gets while its packets wait, a newer
    // packet of the link's own may have one ahead of them. The last of these packets may be longer than what is left, and
    // then the application makes up for it before another long one goes ahead. A packet no longer than a piece waits only for
    // what those like it had too much, less than a piece, so that a long reading does not hold up the replies after it.
    // Thus a message waits for as many bytes of newer packets as go out for the application, and about one packet more.
    private LinkedListNode<Entry>? Next()
    {
        LinkedListNode<Entry>? own = _own.Waiting.First;
        LinkedListNode<Entry>? application = _application.Waiting.First;
        if (own is null || application is null || own.Value.Turn < application.Value.Turn)
            return own ?? application;
        int bytes = own.Value.Size;
        bool isShort = bytes <= PacketCutter.PieceBytes;
        if ((isShort ? _shortAhead : _ahead) <= 0 || IsBound(own.Value))
            return application;
        _ahead -= bytes;
        if (isShort)
            _shortAhead -= bytes;
        return own;
    }

    // What begins or ends a subscription keeps its place among the messages of the channel, and the packets behind it wait
    // with it: they may be about what it says.
    private bool IsBound(in Entry own)
    {
        if (own.Packet.Kind is not (Kind.Subscribe or Kind.Subscribed or Kind.Unsubscribe or Kind.Revoked))
            return false;
        foreach (Entry message in _application.Waiting)
        {
            if (message.Turn > own.Turn)
                return false;
            if (message.Packet.Target == own.Packet.Target && message.Packet.Name == own.Packet.Name)
                return true;
        }

        return false;
    }

    // The packet goes out in pieces. From its first one on, no newer packet takes its place.
    private PacketCutter Begin(LinkedListNode<Entry> node)
    {
        if (_begun == node)
            return _cutter!;
        Entry entry = node.Value;
        if (entry.Latest)
        {
            _latest.Remove(KeyOf(entry.Packet));
            node.Value = new Entry(entry.Packet, entry.Size, latest: false, entry.Turn, entry.Lane);
        }

        _begun = node;
        return _cutter = new PacketCutter(entry.Packet, entry.Size);
    }

    // Takes an entry out of the line. It still counts until it is forgotten.
    private void Unlink(LinkedListNode<Entry> node)
    {
        Entry entry = node.Value;
        entry.Lane.Waiting.Remove(node);
        if (entry.Latest)
            _latest.Remove(KeyOf(entry.Packet));
        if (_begun == node)
        {
            _begun = null;
            _cutter = null;
        }

        // Nothing waits any more that could make up for what went ahead.
        if (_application.Waiting.Count == 0)
        {
            _ahead = Math.Max(_ahead, 0);
            _shortAhead = Math.Max(_shortAhead, 0);
        }
    }

    private void Forget(in Entry entry)
    {
        entry.Lane.Count--;
        entry.Lane.Bytes -= entry.Size;
        TellOfRoom();
    }

    // Room was made. Refusals and room are noted under the same lock, so no refusal goes without its call.
    private void TellOfRoom()
    {
        if (!_wantsRoom || _refusing || _writable is null)
            return;
        _wantsRoom = false;
        ThreadPool.UnsafeQueueUserWorkItem(static writable => writable(), _writable, preferLocal: false);
    }

    /// <summary>The packet carries data of the application. The host's answer to a published message carries none.</summary>
    internal static bool IsOfApplication(Packet packet) =>
        packet.Kind == Kind.Message || (packet.Kind == Kind.Publish && packet.Data is not null);

    private static (int Kind, string Target, string Name, string Actor, long Id) KeyOf(Packet packet) =>
        ((int)packet.Kind, packet.Target, packet.Name, packet.Actor, packet.Id);

    // One sort of packets: those that wait, in the order of their turns, and what they and the one that the connection is
    // being given take up of the limits.
    private sealed class Lane
    {
        public readonly LinkedList<Entry> Waiting = new();
        public int Count;
        public long Bytes;
    }

    private readonly struct Entry(Packet packet, int size, bool latest, long turn, Lane lane)
    {
        public Packet Packet { get; } = packet;
        public int Size { get; } = size;
        public bool Latest { get; } = latest;
        public long Turn { get; } = turn;
        public Lane Lane { get; } = lane;
    }
}
