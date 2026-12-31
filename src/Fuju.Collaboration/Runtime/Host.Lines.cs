using System.Security.Cryptography;
using System.Text;

namespace Fuju.Collaboration;

// Participants and their connections. A participation outlives its connection; everything a connection was told, or waits
// to be told, ends with it.
public sealed partial class Host
{
    private const string ParticipationEnded = "The participation has ended.";
    private const string NoPlace = "The message has no place here.";

    private enum Stage : byte
    {
        Joining,
        Loading,
        Ready,
        Ended,
    }

    // One participation, from the first join until it is forgotten.
    private sealed class Member(string name, string credential)
    {
        public readonly string Name = name;

        // Known to this participant's session only, and asked for when it returns.
        public readonly string Credential = credential;
        public Line? Line;

        // Of the last connection. Changed inside the lock.
        public ConnectionEnd End;
        public volatile bool IsForgotten;

        // The highest request number used. It outlives the answers, and nothing up to it ever runs again.
        public long Last;
        public readonly Dictionary<long, Entry> Kept = [];
        public readonly Queue<long> Finished = new();
    }

    // One connection of a participant.
    private sealed class Line
    {
        private TaskCompletionSource? _handling;

        public Line(Host host, string participant, IConnection connection)
        {
            Participant = participant;
            MaxMessageBytes = connection.MaxMessageBytes;

            // The link counts the packet it is sending as well. It is not one that waits.
            Link = new Link(connection, Math.Min(host._capacity, int.MaxValue - 1) + 1, packet => host.Receive(this, packet),
                () => host.Lost(this), () => host.Enter(() => host.Continue(this)));
        }

        public readonly string Participant;
        public readonly int MaxMessageBytes;
        public readonly Link Link;
        public readonly TaskCompletionSource Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Used in turns only: what the participant has, what is left of their first picture, and what is to be said next.
        public readonly Dictionary<Topic, Copy> Copies = [];
        public readonly Queue<KeyValuePair<Topic, Packet>> First = new();
        public readonly Queue<Topic> Due = new();
        public readonly List<Packet> Records = [];
        public Func<Packet>? Answer;
        public Member? Member;
        public bool IsNew;

        // The objects a participant who chooses has asked to be shown, with the number of each request, and how long their
        // names are together. Null for one who is shown everything.
        public Dictionary<string, long>? Watches;
        public long WatchedLength;

        // Changed inside the lock.
        public volatile Stage Stage;

        public bool Shows(Topic topic) => Watches is null || Watches.ContainsKey(topic.Target);

        // The participant's next message is read when this one is dealt with, its answer included.
        public TaskCompletionSource Handle()
        {
            var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _handling, handling);
            return handling;
        }

        public void Handled() => Interlocked.Exchange(ref _handling, null)?.TrySetResult();

        // Lets go of whoever waits for this connection.
        public void Release(Exception error)
        {
            Accepted.TrySetException(error);
            Handled();
        }
    }

    /// <summary>
    /// Lets the participant at the other end of a connection join, or return after their connection was lost. Completes
    /// once everything they may read now is on its way to them. The other end joins with <see cref="Session.JoinAsync"/> or
    /// <see cref="Session.JoinOnDemandAsync"/> at the same time, so start both before waiting for either.
    /// </summary>
    /// <remarks>The host owns the connection from here on and disposes it when it ends, also when the join fails.</remarks>
    /// <param name="connection">The host's end of the connection.</param>
    /// <param name="participant">
    /// Who is at the other end, as the application has verified it. The name stands for this one participation: the same
    /// account on two devices has two names.
    /// </param>
    /// <param name="cancellationToken">Gives up waiting for the participant and ends the connection.</param>
    /// <exception cref="InvalidOperationException">The participant was refused, for the reason the message gives.</exception>
    /// <exception cref="IOException">The connection ended first. The cause is what it failed with, if it was not closed: an
    /// <see cref="InvalidDataException"/> for a message that cannot be read.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public Task AcceptAsync(IConnection connection, string participant, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrEmpty(participant);
        var line = new Line(this, participant, connection);
        bool open;
        lock (_gate)
        {
            open = !_disposed;
            if (open)
                _lines.Add(line);
            else
                line.Stage = Stage.Ended;
        }
        if (!open)
        {
            line.Link.Close();
            throw new ObjectDisposedException(nameof(Host));
        }
        line.Link.Start();
        return JoinedAsync(line, cancellationToken);
    }

    /// <summary>
    /// Joins a participant within this process, such as the person at the host's own window. Their operations wait their
    /// turn, are checked and are recorded like anyone else's.
    /// </summary>
    /// <param name="participant">The name of this one participation.</param>
    /// <param name="cancellationToken">Gives up joining.</param>
    /// <exception cref="InvalidOperationException">The participant was refused, for the reason the message gives.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public Task<Session> JoinLocalAsync(string participant, CancellationToken cancellationToken = default) =>
        JoinHereAsync(participant, Session.JoinAsync, cancellationToken);

    /// <summary>
    /// Joins a participant within this process as <see cref="JoinLocalAsync"/> does, with a session that is sent only what it
    /// watches: see <see cref="Session.JoinOnDemandAsync"/>.
    /// </summary>
    /// <param name="participant">The name of this one participation.</param>
    /// <param name="cancellationToken">Gives up joining.</param>
    /// <exception cref="InvalidOperationException">The participant was refused, for the reason the message gives.</exception>
    /// <exception cref="ObjectDisposedException">The host is disposed.</exception>
    public Task<Session> JoinLocalOnDemandAsync(string participant, CancellationToken cancellationToken = default) =>
        JoinHereAsync(participant, Session.JoinOnDemandAsync, cancellationToken);

    private async Task<Session> JoinHereAsync(string participant, Func<IConnection, string, CancellationToken, Task<Session>> join,
        CancellationToken cancellationToken)
    {
        // Within the process nothing is too long to hand over.
        (IConnection hostEnd, IConnection sessionEnd) = Connections.Pair(maxMessageBytes: Array.MaxLength);
        Task accepting = AcceptAsync(hostEnd, participant, cancellationToken);

        // Called before the first wait, so that the session belongs where the caller is.
        Task<Session> joining = join(sessionEnd, _contract, cancellationToken);
        try
        {
            await accepting.ConfigureAwait(false);
        }
        catch
        {
            // The host's reason is the one to give. The session's end fails with it.
            await sessionEnd.DisposeAsync().ConfigureAwait(false);
            await ((Task)joining).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
        try
        {
            return await joining.ConfigureAwait(false);
        }
        catch
        {
            // Nobody holds the session, so nobody can return to it.
            Forget(participant);
            throw;
        }
    }

    // The connection of a participant who is ready, for the channels.
    internal Link? FindLink(string participant)
    {
        lock (_gate)
            return _members.TryGetValue(participant, out Member? member) && member.Line is { Stage: Stage.Ready } line ? line.Link : null;
    }

    // What the channels are told. Inside the lock:
    partial void ChannelReceived(string participant, Packet packet);

    partial void ChannelsLost(string participant);

    // In a turn, without the lock, since it asks the application:
    partial void RefreshChannels();

    private async Task JoinedAsync(Line line, CancellationToken cancellationToken)
    {
        using (cancellationToken.UnsafeRegister((_, token) =>
        {
            if (line.Accepted.TrySetCanceled(token))
                Enter(() => End(line, new OperationCanceledException(token), ConnectionEnd.Left));
        }, null))
            await line.Accepted.Task.ConfigureAwait(false);
    }

    private ValueTask Receive(Line line, Packet packet)
    {
        if (line.Stage == Stage.Ended)
            return default;
        TaskCompletionSource handling = line.Handle();
        Enter(() =>
        {
            try
            {
                Handle(line, packet);
            }
            catch (Exception exception)
            {
                // Better no connection than one that waits for an answer which will not come.
                End(line, exception, ConnectionEnd.Failed);
                Report(exception);
            }

            // Of this message only. When the answer has gone, the next one may be here already, and its answer has to go first
            // before another is made.
            if (line.Answer is null)
                handling.TrySetResult();
        });
        // Disposing the host drops the turns that wait, and may have done so just now.
        if (line.Stage == Stage.Ended)
            line.Handled();
        return new ValueTask(handling.Task);
    }

    private void Handle(Line line, Packet packet)
    {
        if (line.Stage == Stage.Ended || line.Member is { IsForgotten: true })
            return;
        bool ready = line.Stage == Stage.Ready;
        if (line.Stage == Stage.Joining && packet.Kind == Kind.Join)
        {
            Join(line, packet);
        }
        else if (ready && packet.Kind == Kind.Invoke && packet.Id > 0)
        {
            Invoke(line, line.Member!, packet);
        }
        else if (ready && packet.Kind == Kind.Inspect && packet.Id > 0)
        {
            Inspect(line, line.Member!, packet.Id);
        }
        else if (line.Watches is not null && line.Stage is Stage.Loading or Stage.Ready && packet.Kind is Kind.Watch or Kind.Unwatch &&
            packet.Id > 0 && packet.Target.Length > 0)
        {
            if (packet.Kind == Kind.Watch)
                Watch(line, packet.Target, packet.Id);
            else
                Unwatch(line, packet.Target, packet.Id);
        }
        else if (ready && packet.Kind >= Kind.Subscribe)
        {
            try
            {
                lock (_gate)
                {
                    if (line.Stage == Stage.Ready)
                        ChannelReceived(line.Participant, packet);
                }
            }
            catch (Exception exception)
            {
                Report(exception);
            }
        }
        else
        {
            End(line, new InvalidOperationException($"'{line.Participant}' sent a message that has no place here."), ConnectionEnd.BadMessage, NoPlace);
        }
    }

    private void Join(Line line, Packet packet)
    {
        if (packet.Name != _contract)
        {
            End(line, new InvalidOperationException($"'{line.Participant}' was made for another contract than '{_contract}'."), ConnectionEnd.Ended,
                $"The host was made for the contract '{_contract}'.");
            return;
        }
        if (packet.Data is { } chosen)
        {
            try
            {
                line.Watches = ReadingSelection.Read(chosen);
            }
            catch (InvalidDataException)
            {
                End(line, new InvalidOperationException($"'{line.Participant}' asked for readings in a way that makes no sense."),
                    ConnectionEnd.BadMessage, NoPlace);
                return;
            }
            line.WatchedLength = line.Watches.Keys.Sum(static target => (long)target.Length);
        }
        Member? member;
        string? refusal = null;
        lock (_gate)
        {
            _members.TryGetValue(line.Participant, out member);
            if (packet.Detail is not { } credential)
            {
                if (member is not null)
                {
                    refusal = "The participant has already joined.";
                }
                else
                {
                    member = new Member(line.Participant, RandomNumberGenerator.GetHexString(64));
                    _members.Add(member.Name, member);
                    line.IsNew = true;
                }
            }
            else if (member is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(member.Credential), Encoding.UTF8.GetBytes(credential)))
            {
                refusal = ParticipationEnded;
            }
        }
        if (refusal is not null)
        {
            End(line, new InvalidOperationException(refusal), ConnectionEnd.Ended, refusal);
            return;
        }

        // The connection before this one goes first: nothing it still delivers counts.
        if (member!.Line is { } previous)
            End(previous, new IOException("The participant returned on another connection."), ConnectionEnd.Replaced);

        // Everyone else first. This connection is not open yet: it is told nothing before its own first picture is made.
        if (line.Watches is null)
            RefreshAll();
        else
            ReadAgain(TopicsFor(line));
        bool known;
        lock (_gate)
        {
            if (_disposed || line.Stage != Stage.Joining)
                return;

            // The application may have been told of the lost connection just now, and have forgotten the participant.
            known = _members.GetValueOrDefault(member.Name) == member;
            if (known)
            {
                line.Member = member;
                line.Stage = Stage.Loading;
                member.Line = line;
                member.End = ConnectionEnd.None;
            }
        }
        if (!known)
        {
            End(line, new InvalidOperationException(ParticipationEnded), ConnectionEnd.Ended, ParticipationEnded);
            return;
        }
        if (!Post(line, new Packet(Kind.Welcome, Actor: member.Name, Detail: member.Credential)))
            return;
        Load(line);
        Flush(line);
    }

    // The link has room again after it had none.
    private void Continue(Line line)
    {
        if (line.Stage is Stage.Loading or Stage.Ready)
            Flush(line);
    }

    // The link has closed, whoever closed it. What it received before has been dealt with.
    private void Lost(Line line)
    {
        ConnectionEnd end = line.Link.End;
        Exception? fault = line.Link.Fault;
        var error = new IOException("The connection ended before the participant had joined.", fault);

        // When the host has ended it, the host is about to say why.
        if (line.Stage != Stage.Ended)
            line.Accepted.TrySetException(error);
        Enter(() =>
        {
            bool wasReady = line.Stage == Stage.Ready;
            End(line, error, end);
            if (wasReady)
                Explain(line, end, fault);
            lock (_gate)
                _lines.Remove(line);
        });
    }

    // Says why the connection of a participant who had joined was lost, unless it was simply closed. Whoever was joining has
    // it in the exception.
    private void Explain(Line line, ConnectionEnd end, Exception? fault)
    {
        if (end == ConnectionEnd.BadMessage)
            Report(new InvalidOperationException($"'{line.Participant}' sent a message that cannot be read.", fault));
        else if (end == ConnectionEnd.Failed)
            Report(fault!);
        else if (end == ConnectionEnd.Broken)
            WriteTrace(new IOException($"The connection to '{line.Participant}' broke.", fault));
    }

    // Ends a connection once. A participant who is still joining is told why.
    private void End(Line line, Exception error, ConnectionEnd end, string? refusal = null)
    {
        Stage stage;
        lock (_gate)
        {
            stage = line.Stage;
            if (stage == Stage.Ended)
                return;
            line.Stage = Stage.Ended;
            if (line.Member is { } member && member.Line == line)
            {
                member.Line = null;
                member.End = member.IsForgotten ? ConnectionEnd.Ended : end;
                if (stage == Stage.Ready)
                    LoseChannels(member.Name);
                else if (line.IsNew && _members.GetValueOrDefault(member.Name) == member)
                    _members.Remove(member.Name);
            }
        }
        line.Copies.Clear();
        line.First.Clear();
        line.Due.Clear();
        line.Records.Clear();
        line.Answer = null;
        line.Watches?.Clear();

        // What still waits is not sent any more. The refusal is: a closing link sends what it has accepted.
        line.Link.Discard(static _ => true);
        if (stage != Stage.Ready && refusal is not null)
            line.Link.Post(new Packet(Kind.Denied, Detail: refusal));
        line.Link.Close();
        line.Release(error);
        if (stage != Stage.Ready)
            return;
        if (refusal is not null)
            Report(error);
        foreach (Action<string> handler in Delegate.EnumerateInvocationList(Disconnected))
        {
            try
            {
                handler(line.Participant);
            }
            catch (Exception exception)
            {
                Report(exception);
            }
        }
    }

    private void Leave(Member member)
    {
        if (member.Line is { } line)
            End(line, new IOException(ParticipationEnded), ConnectionEnd.Ended);
    }

    // Inside the lock, where the channels expect it.
    private void LoseChannels(string participant)
    {
        try
        {
            ChannelsLost(participant);
        }
        catch (Exception exception)
        {
            Enter(() => Report(exception));
        }
    }

    private Line[] OpenLines()
    {
        lock (_gate)
        {
            List<Line> open = [];
            foreach (Member member in _members.Values)
            {
                if (member.Line is { Stage: Stage.Loading or Stage.Ready } line)
                    open.Add(line);
            }
            return [.. open];
        }
    }
}
