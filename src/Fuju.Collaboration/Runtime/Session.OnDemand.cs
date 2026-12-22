namespace Fuju.Collaboration;

// Reading on demand: the host sends what is watched here, and nothing else.
public sealed partial class Session
{
    // The targets that are watched and the number of each subscription. Null when the host sends all the participant may read.
    // A target that is watched anew gets another number, so that what was on its way for the last one does not count.
    private readonly Dictionary<string, long>? _watched;

    // The number of the last change: that a target began to be watched, which numbers the subscription, or that one ended.
    private long _lastChange;

    // How many bytes they take in the request to join.
    private long _watchedBytes;

    /// <summary>Joins a host and reads on demand: the host sends only the targets that are watched.</summary>
    /// <remarks>
    /// <para>
    /// For a host with far more targets than one person looks at. The first <see cref="Reading{T}"/> of a target asks the host
    /// for it, so its value arrives a moment later, and disposing the last one ends that. A target can be watched before it
    /// exists and before the participant may read it. One that is watched anew shows nothing of what was read before.
    /// </para>
    /// <para>
    /// Operations need no reading. The receipt of one on a target that is not watched has no
    /// <see cref="Receipt.RequiredVersion"/>, and <see cref="Recorded"/> is not raised for it.
    /// </para>
    /// <para>
    /// What is watched can change during a disconnection. <see cref="ReconnectAsync"/> names all of it to the host in one
    /// message, and fails with an <see cref="IOException"/> on a connection that does not carry a message of that length.
    /// </para>
    /// </remarks>
    /// <param name="connection">The connection to the host. The session closes it, also when joining fails.</param>
    /// <param name="contract">The name of the operations and readings both sides were built for. The host refuses another.</param>
    /// <param name="cancellationToken">Gives up joining.</param>
    /// <returns>The session, which reads nothing yet.</returns>
    /// <exception cref="UnauthorizedAccessException">The host refused.</exception>
    /// <exception cref="IOException">The connection ended first.</exception>
    public static Task<Session> JoinOnDemandAsync(IConnection connection, string contract, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrEmpty(contract);
        return new Session(contract, onDemand: true).StartAsync(connection, cancellationToken);
    }

    // Under the lock, for the first reading of a target. Refuses what the host could not be told, now or when the participant
    // returns: a reading that never gets a value would look like one of a target that does not exist.
    private void Subscribe(string target)
    {
        if (_watched is null || _ended is not null)
            return;
        if (_watched.Count == ReadingSelection.Limit)
            throw new InvalidOperationException($"A session that reads on demand watches at most {ReadingSelection.Limit} targets at a time.");

        // This also throws for a name that is not valid text, which would reach the host as another.
        int bytes = ReadingSelection.Measure(target);
        Line? line = _line;
        if (line is not null && !CanJoin(line, bytes))
            throw new InvalidOperationException("The names of all targets that are watched have to fit into one message of the connection.");
        _watched.Add(target, ++_lastChange);
        _watchedBytes += bytes;
        if (line is null)
            return;
        line.Due.Add(_lastChange, target);
        Sync(line);
    }

    // Under the lock, when the last reading of a target was disposed. What was read goes as well, or it would flash up when
    // the target is watched again.
    private void Unsubscribe(string target)
    {
        if (_watched is null || !_watched.Remove(target, out long number))
            return;
        _watchedBytes -= ReadingSelection.Measure(target);
        _stored.Remove(target);
        if (_line is not { } line)
            return;
        line.Loaded.Remove(target);

        // A subscription the host has yet to hear of leaves nothing to tell.
        if (!line.Due.Remove(number))
            line.Due.Add(++_lastChange, target);
        Sync(line);
    }

    // Under the lock. The number of the subscription to a target. Zero without one, and when the host sends everything.
    private long NumberOf(string target) => _watched?.GetValueOrDefault(target) ?? 0;

    // Under the lock. False for what was on its way when its subscription ended. The host names the subscription in all it
    // says of a target. The Id of a record is taken, by the request it is about.
    private bool IsCurrent(Packet packet) =>
        _watched is null ||
        (_watched.TryGetValue(packet.Target, out long number) &&
            number == (packet.Kind == Kind.Record ? packet.Version : packet.Id));

    // Under the lock. Asks to join with the targets that are watched at this moment. The host hears of later changes when the
    // connection is open.
    private bool Join(Line line)
    {
        var join = new Packet(Kind.Join, Name: _contract, Detail: _credential);
        if (_watched is null)
            return line.Link.Post(join);
        if (!CanJoin(line, more: 0))
            return false;
        line.Told = new Dictionary<string, long>(_watched, StringComparer.Ordinal);
        line.Due.Clear();
        return line.Link.Post(join with { Data = ReadingSelection.Write(line.Told) });
    }

    private bool CanJoin(Line line, long more) =>
        PacketFormat.Measure(new Packet(Kind.Join, Name: _contract, Detail: _credential)) + _watchedBytes + more <= line.MaxMessageBytes;

    // Under the lock. Tells the host of the changes it has yet to hear of, in their order and while there is room. The rest
    // follows when the connection has sent something.
    private void Sync(Line line)
    {
        while (line.Step == Step.Open && line.Due.Count > 0)
        {
            (long change, string target) = line.Due.First();
            if (NumberOf(target) == change)
            {
                if (!line.Link.Post(new Packet(Kind.Watch, target, Id: change)))
                    return;
                line.Told.Add(target, change);
            }
            else
            {
                if (!line.Link.Post(new Packet(Kind.Unwatch, target, Id: line.Told[target])))
                    return;
                line.Told.Remove(target);
            }

            line.Due.Remove(change);
        }
    }

    // Called by the link, on any thread, when it has room again after it had none.
    private void Continue(Line line)
    {
        lock (_gate)
        {
            if (ReferenceEquals(line, _line))
                Sync(line);
        }
    }
}
