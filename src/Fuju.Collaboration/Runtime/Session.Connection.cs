namespace Fuju.Collaboration;

public sealed partial class Session
{
    // How many messages can wait to be written. A session that reads on demand has room for all its subscriptions besides, so
    // that opening a window full of readings does not keep the next operation from being sent.
    private const int Capacity = 256;

    private const string CannotBeUsed = "The host sent a message that cannot be used.";

    // The connection that counts. What any other still delivers is ignored.
    private Line? _line;

    // Proves to the host that a later connection continues this participation.
    private string? _credential;

    private enum Step { Joining, Loading, Checking, Open }

    /// <summary>The connection while it can be used, otherwise null. Read it in the serial scope.</summary>
    internal Link? ActiveLink => _line is { Step: Step.Open } line ? line.Link : null;

    /// <summary>Takes a message of the shared channels, in the serial scope.</summary>
    partial void ChannelReceived(Packet packet);

    /// <summary>The connection the channels used is gone. Called in the serial scope.</summary>
    partial void ChannelsLost();

    private async Task<Session> StartAsync(IConnection connection, CancellationToken cancellationToken)
    {
        await OpenAsync(connection, cancellationToken);
        return this;
    }

    // Awaits on the caller's context, so that what the application does next comes before the messages that follow.
    private async Task OpenAsync(IConnection connection, CancellationToken cancellationToken)
    {
        var line = new Line();
        lock (_gate)
        {
            if (_ended is null)
            {
                line.Link = _watched is null
                    ? new Link(connection, Capacity, packet => ReceiveAsync(line, packet), () => Closed(line))
                    : new Link(connection, Capacity + ReadingSelection.Limit, packet => ReceiveAsync(line, packet), () => Closed(line),
                        () => Continue(line));
                line.MaxMessageBytes = connection.MaxMessageBytes;
                if (_line is { } replaced)
                    Drop(replaced, new IOException("A newer connection took the place of this one."), ConnectionEnd.Replaced);
                _line = line;
            }
        }

        if (line.Link is null)
        {
            await connection.DisposeAsync();
            ObjectDisposedException.ThrowIf(_disposed, this);
            throw new UnauthorizedAccessException(_ended);
        }

        line.Link.Start();
        lock (_gate)
        {
            if (ReferenceEquals(line, _line) && !Join(line))
            {
                Drop(line, new IOException(_watched is null
                    ? "The connection did not take the request to join."
                    : "The connection did not take the request to join, which names every target that is watched."),
                    ConnectionEnd.Failed);
            }
        }

        Notify();
        CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(_ => Cancel(line, cancellationToken), null);
        try
        {
            await line.Opened.Task;
        }
        finally
        {
            registration.Unregister();
        }
    }

    private void Cancel(Line line, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (line.Step != Step.Open)
                Drop(line, new OperationCanceledException(cancellationToken), ConnectionEnd.Left);
        }

        Notify();
    }

    // Called by the link, once, on any thread.
    private void Closed(Line line)
    {
        if (_context is null)
            Lost();
        else
            _context.Post(_ => Lost(), null);

        void Lost()
        {
            lock (_gate)
            {
                ConnectionEnd end = line.Link.End;
                Exception? fault = line.Link.Fault;
                Drop(line, new IOException(end switch
                {
                    ConnectionEnd.Broken => "The connection broke.",
                    ConnectionEnd.BadMessage => CannotBeUsed,
                    ConnectionEnd.Failed => "A message of the host could not be dealt with.",
                    _ => "The connection was closed.",
                }, fault), end);
            }

            Drain();
        }
    }

    // Called by the link for one message after another. The next is read when the application has been told of this one, so
    // no more of them pile up here than the link holds. Giving the connection up ends the wait, also when the application's
    // thread never gets to it.
    private ValueTask ReceiveAsync(Line line, Packet packet)
    {
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!ReferenceEquals(line, _line))
                return ValueTask.CompletedTask;
            line.Handled = handled;
        }

        if (_context is null)
            Handle(line, packet, handled);
        else
            _context.Post(_ => Handle(line, packet, handled), null);
        return new ValueTask(handled.Task);
    }

    private void Handle(Line line, Packet packet, TaskCompletionSource handled)
    {
        lock (_gate)
        {
            if (ReferenceEquals(line, _line) && !Take(line, packet))
                Drop(line, new IOException(CannotBeUsed), ConnectionEnd.BadMessage);
            _notices.Enqueue(() => handled.TrySetResult());
        }

        Drain();
    }

    // Under the lock, for the connection that counts. False when the message makes no sense where it came.
    private bool Take(Line line, Packet packet)
    {
        switch (packet.Kind)
        {
            case Kind.Denied:
                End(packet.Detail ?? "The host refused the participation.");
                return true;

            case Kind.Welcome when line.Step == Step.Joining:
                if (packet.Actor.Length == 0 || string.IsNullOrEmpty(packet.Detail) ||
                    (_credential is not null && packet.Actor != Participant))
                    return false;
                Participant = packet.Actor;
                _credential = packet.Detail;
                line.Step = Step.Loading;
                return true;

            case Kind.Reading or Kind.Removed or Kind.Record when line.Step >= Step.Loading && !IsCurrent(packet):
                return true;

            case Kind.Reading when line.Step >= Step.Loading:
                if (packet.Target.Length == 0 || packet.Version <= 0)
                    return false;
                Dictionary<string, Stored> readings = line.Step == Step.Loading ? line.Loaded : _stored;
                if (readings.TryGetValue(packet.Target, out Stored? known) && known.Version >= packet.Version)
                    return true;
                var arrived = new Stored(packet.Target, ++_stamp, packet.Name, packet.Version, packet.Data ?? []);
                readings[packet.Target] = arrived;
                if (line.Step != Step.Loading && _views.ContainsKey(packet.Target))
                    _notices.Enqueue(() => Show([arrived]));
                return true;

            case Kind.Removed when line.Step == Step.Loading:
                line.Loaded.Remove(packet.Target);
                return true;

            case Kind.Removed when line.Step > Step.Loading:
                // Nothing is kept of the target, its version included: it may come back with the same one.
                if (_stored.Remove(packet.Target))
                {
                    var gone = new Stored(packet.Target, ++_stamp);
                    _notices.Enqueue(() => Show([gone]));
                }

                return true;

            case Kind.Ready when line.Step == Step.Loading:
                Load(line);
                line.Step = Step.Checking;
                Check(line);
                return true;

            case Kind.Reply when line.Step >= Step.Loading:
                if (_pending.Remove(packet.Id, out Pending? pending))
                {
                    // The reading that shows the result belongs to the subscription the request was sent under. When that has
                    // ended the reading does not count any more, and a later subscription may get none: the host may have
                    // closed the target since, or have taken the right to read it.
                    bool isShown = packet.Version > 0 &&
                        (_watched is null ||
                            (_watched.TryGetValue(pending.Target, out long number) && number == pending.Subscription));
                    Finish(pending, new Receipt(
                        packet.Id, packet.Outcome, isShown ? packet.Version : null, packet.Detail, packet.Order));
                }

                if (line.Step == Step.Checking && packet.Id == line.Inspecting)
                    Check(line);
                return true;

            case Kind.Record when line.Step >= Step.Loading:
                var record = new OperationRecord(
                    new Invocation(packet.Actor, packet.Id, packet.Order, packet.Target, packet.Name), packet.Outcome);
                long subscription = NumberOf(packet.Target);
                if (line.Step == Step.Open)
                    _notices.Enqueue(() => RaiseRecorded(record, subscription));
                else
                    line.Records.Add((record, subscription));
                return true;

            case >= Kind.Subscribe:
                if (line.Step > Step.Loading)
                {
                    try
                    {
                        ChannelReceived(packet);
                    }
                    catch (Exception exception)
                    {
                        _notices.Enqueue(() => Report(exception));
                    }
                }

                return true;

            default:
                return false;
        }
    }

    // Everything the participant may read now has arrived. It takes the place of what was there at one moment, and what did
    // not come again was taken away during the disconnection.
    private void Load(Line line)
    {
        var stored = new Dictionary<string, Stored>(line.Loaded.Count, StringComparer.Ordinal);
        var changes = new List<Stored>();
        foreach (Stored loaded in line.Loaded.Values)
        {
            if (_stored.TryGetValue(loaded.Target, out Stored? known) && known.HasContentOf(loaded))
            {
                stored.Add(known.Target, known);
                continue;
            }

            loaded.Stamp = ++_stamp;
            stored.Add(loaded.Target, loaded);
            changes.Add(loaded);
        }

        foreach (string target in _stored.Keys)
        {
            if (!stored.ContainsKey(target))
                changes.Add(new Stored(target, ++_stamp));
        }

        _stored = stored;
        _notices.Enqueue(() => Show([.. changes]));
    }

    // Asks what became of the requests that wait, one at a time so that the answers always have room, then opens the
    // session. Asking never makes the host run anything.
    private void Check(Line line)
    {
        foreach (long number in _pending.Keys)
        {
            line.Inspecting = number;
            if (!line.Link.Post(new Packet(Kind.Inspect, Id: number)))
                Drop(line, new IOException("The connection did not take a question about an earlier request."), ConnectionEnd.Failed);
            return;
        }

        _notices.Enqueue(() => Open(line));
    }

    // Runs after the readings have been shown and the answers given, so that nobody can operate on what was there before.
    private void Open(Line line)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(line, _line))
                return;
            line.Step = Step.Open;
            Sync(line);
        }

        SetEnd(ConnectionEnd.None);
        SetOnline(true);
        foreach ((OperationRecord record, long subscription) in line.Records)
            RaiseRecorded(record, subscription);
        line.Opened.TrySetResult();
    }

    // The target may have been given up since the record arrived, and watched again.
    private void RaiseRecorded(OperationRecord record, long subscription)
    {
        lock (_gate)
        {
            if (NumberOf(record.Invocation.Target) != subscription)
                return;
        }

        Raise(Recorded, record);
    }

    private void SetOnline(bool value)
    {
        _isOnline = value;
        if (IsTracked)
            _online.Value = value;
    }

    private void SetEnd(ConnectionEnd value)
    {
        _lastEnd = value;
        if (IsTracked)
            _connectionEnd.Value = (int)value;
    }

    // Under the lock. Gives up a connection, if it is the one that counts. The requests that wait can still be asked about.
    private void Drop(Line line, Exception reason, ConnectionEnd end)
    {
        if (!ReferenceEquals(line, _line))
            return;
        _line = null;
        line.Link.Close();
        line.Handled?.TrySetResult();
        if (line.Step > Step.Loading)
        {
            try
            {
                ChannelsLost();
            }
            catch (Exception exception)
            {
                _notices.Enqueue(() => Report(exception));
            }
        }

        _notices.Enqueue(() => SetEnd(end));
        if (line.Step != Step.Open)
        {
            _notices.Enqueue(() => line.Opened.TrySetException(reason));
            return;
        }

        _notices.Enqueue(() => SetOnline(false));
        if (!_disposed)
            _notices.Enqueue(() => Raise(Disconnected));

        // Whoever was joining has it in the exception.
        if (end is ConnectionEnd.BadMessage or ConnectionEnd.Failed)
            _notices.Enqueue(() => Report(reason));
        else if (end == ConnectionEnd.Broken)
            _notices.Enqueue(() => Write(reason));
    }

    // Under the lock. The participation is over: the host refused, or the session is disposed. What it showed goes before
    // anyone is told, so that nobody takes it for the state things are in now. What became of the requests that wait can no
    // longer be asked.
    private void End(string reason)
    {
        _ended ??= reason;
        ConnectionEnd end = _disposed ? ConnectionEnd.Left : ConnectionEnd.Ended;
        var gone = new Stored[_views.Count];
        int count = 0;
        foreach (string target in _views.Keys)
            gone[count++] = new Stored(target, ++_stamp);
        _stored.Clear();
        _notices.Enqueue(() =>
        {
            SetOnline(false);
            Show(gone);
        });
        if (_line is { Step: Step.Open } open)
            Drop(open, new IOException(reason), end);
        foreach (KeyValuePair<long, Pending> request in _pending)
            Finish(request.Value, new Receipt(request.Key, Outcome.Unknown, Reason: reason));
        _pending.Clear();
        if (_line is { } joining)
            Drop(joining, _disposed ? new ObjectDisposedException(nameof(Session), reason) : new UnauthorizedAccessException(reason), end);
    }

    /// <summary>One connection and how far it has come.</summary>
    private sealed class Line
    {
        public Link Link = null!;
        public int MaxMessageBytes;
        public Step Step;
        public long Inspecting;

        // Lets the link go on when the message it waits for no longer matters.
        public TaskCompletionSource? Handled;

        public readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Kept back until the connection is open: a connection that fails before leaves nothing half shown.
        public readonly Dictionary<string, Stored> Loaded = new(StringComparer.Ordinal);
        public readonly List<(OperationRecord Record, long Subscription)> Records = [];

        // On demand: the subscriptions the host was told of, and by their numbers the changes it has yet to hear of. These are
        // the beginnings of what is watched now and the ends of what it was told of, and never more.
        public Dictionary<string, long> Told = new(StringComparer.Ordinal);
        public readonly SortedDictionary<long, string> Due = [];
    }
}
