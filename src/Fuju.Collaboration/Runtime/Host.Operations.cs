namespace Fuju.Collaboration;

// Requests: each runs at most once, in the order the host takes them, and every one is answered. A number is used up when
// it arrives, or when the participant asks about it first.
public sealed partial class Host
{
    // The host's own answers. They do not say whether an object exists that the participant may not know of.
    private const string NotAvailable = "This is not available.";
    private const string OtherFormat = "The argument has a different format.";
    private const string BadArgument = "The argument could not be read.";
    private const string Stopped = "The operation stopped part way.";
    private const string OtherRequest = "The number was used for another request.";
    private const string NeverArrived = "The request never arrived and was not carried out.";
    private const string Expired = "The answer is no longer kept.";

    private long _order;

    // One operation of an object. Reading the argument comes apart from running, since a request whose argument cannot be
    // read has certainly not run.
    internal sealed class Operation(string format, Func<string, bool> canInvoke, Func<byte[], Func<Invocation, Decision>> bind)
    {
        public readonly string Format = format;
        public readonly Func<string, bool> CanInvoke = canInvoke;
        public readonly Func<byte[], Func<Invocation, Decision>> Bind = bind;
    }

    // What is kept of a request. Its argument is not, only a hash that tells another request under the same number.
    private sealed class Entry(int? content)
    {
        public readonly int? Content = content;
        public Topic? Topic;
        public Outcome Outcome;
        public string? Reason;

        // The reason is the application's. It can tell what the object holds, so it is for those who may read the object.
        public bool IsPrivate;
        public long Version;
        public long Order;
    }

    internal void Add(Topic topic, string action, Operation operation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(topic.Closed, topic);
            if (!topic.Operations.TryAdd(action, operation))
                throw new ArgumentException("The object already has an operation of this name.", nameof(action));
        }
    }

    private void Invoke(Line line, Member member, Packet packet)
    {
        var hash = new HashCode();
        hash.Add(packet.Target);
        hash.Add(packet.Name);
        hash.Add(packet.Detail);
        hash.AddBytes(packet.Data);
        int content = hash.ToHashCode();
        long number = packet.Id;
        if (number <= member.Last)
        {
            Entry? known = member.Kept.GetValueOrDefault(number);
            if (known?.Content is { } first && first != content)
                known = new Entry(content) { Outcome = Outcome.Rejected, Reason = OtherRequest };
            Answer(line, member, number, known);
            return;
        }

        // A connection delivers in order, so numbers that were passed over are lost.
        Void(member, number - 1);
        member.Last = number;
        var entry = new Entry(content);
        member.Kept.Add(number, entry);
        List<Line> observers = Run(member, packet, entry);
        Conclude(member, number);
        if (entry.Outcome != Outcome.Rejected)
        {
            var record = new Packet(Kind.Record, packet.Target, packet.Name, member.Name, number, Order: entry.Order, Outcome: entry.Outcome);
            foreach (Line observer in observers)
            {
                if (observer.Stage != Stage.Ready || !Permits(entry.Topic!.CanRead, observer.Participant))
                    continue;
                if (observer.Copies.TryGetValue(entry.Topic, out Copy? copy))
                    copy.HasRecords = true;

                // Each is told the number they watch the object under. When it has just closed, they have no copy any more.
                Tell(observer, observer.Watches is { } watches ? record with { Version = watches.GetValueOrDefault(packet.Target) } : record);
            }
        }
        Answer(line, member, number, entry);
    }

    // Checks the request when its turn has come, and carries it out. Returns the connections that have the object, among
    // which are all that may hear of the result.
    private List<Line> Run(Member member, Packet packet, Entry entry)
    {
        Topic? topic;
        Operation? operation = null;
        lock (_gate)
        {
            if (_topics.TryGetValue(packet.Target, out topic))
                topic.Operations.TryGetValue(packet.Name, out operation);
        }
        entry.Topic = topic;
        entry.Outcome = Outcome.Rejected;
        if (topic is null || operation is null || !Permits(operation.CanInvoke, member.Name) || topic.Closed)
        {
            entry.Reason = NotAvailable;
            return [];
        }
        if (packet.Detail != operation.Format)
        {
            entry.Reason = OtherFormat;
            return [];
        }
        Func<Invocation, Decision> apply;
        try
        {
            apply = operation.Bind(packet.Data ?? []);
        }
        catch (Exception exception)
        {
            Report(exception);
            entry.Reason = BadArgument;
            return [];
        }

        bool couldRead = CanRead(topic, member.Name);

        // The value may have changed without anyone having said so. The application compares with what it is now.
        long version = Sample(topic);
        entry.Order = ++_order;
        try
        {
            Decision decision = apply(new Invocation(member.Name, packet.Id, entry.Order, topic.Target, packet.Name, version));

            // A default or invalid answer leaves open what was done, so it counts as a failure.
            entry.Outcome = decision.Outcome is Outcome.Applied or Outcome.Rejected ? decision.Outcome : Outcome.Failed;
            entry.Reason = decision.Reason;
            entry.IsPrivate = true;
        }
        catch (Exception exception)
        {
            // Something may have changed already, so it is neither rejected nor tried again. The text may be private.
            Report(exception);
            entry.Outcome = Outcome.Failed;
            entry.Reason = Stopped;
        }

        // The object may be closed by the operation, or by someone else before this is over. Its record is the last one then, for
        // those who had the object until now.
        List<Line> observers = Holders(topic);

        // However it went, what did change is sent before the answer that refers to it.
        RefreshAfter(topic);
        if (!topic.Closed)
            observers = Holders(topic);
        bool canRead = CanRead(topic, member.Name);
        entry.Version = canRead ? topic.Version : 0;
        if (entry.IsPrivate && !(couldRead && canRead))
            entry.Reason = null;
        return observers;
    }

    private List<Line> Holders(Topic topic)
    {
        List<Line> holders = [];
        foreach (Line line in OpenLines())
        {
            // Due means that it is on its way, and that it may be read was found a moment ago. A record is short, so it goes
            // to those as well whose connection does not carry the value.
            if (line.Copies.TryGetValue(topic, out Copy? copy) && (copy.Version > 0 || copy.TooLong || (copy.Due && !topic.Closed)))
                holders.Add(line);
        }
        return holders;
    }

    // Says what became of a request and never runs one. A request that has not arrived is made void first, so that "not
    // carried out" stays true.
    private void Inspect(Line line, Member member, long number)
    {
        if (number > member.Last)
            Void(member, number);
        Answer(line, member, number, member.Kept.GetValueOrDefault(number));
    }

    // Uses up the numbers to the last one given. However many that are, only the newest are kept.
    private void Void(Member member, long last)
    {
        for (long left = Math.Min(last - member.Last, _history); left > 0; left--)
        {
            long number = last - left + 1;
            member.Kept.Add(number, new Entry(null) { Outcome = Outcome.Rejected, Reason = NeverArrived });
            Conclude(member, number);
        }
        member.Last = Math.Max(member.Last, last);
    }

    // Only the newest answers are kept. One that is still being made is not in the list, so it cannot be dropped.
    private void Conclude(Member member, long number)
    {
        member.Finished.Enqueue(number);
        if (member.Finished.Count > _history)
            member.Kept.Remove(member.Finished.Dequeue());
    }

    // The answer waits for room while the participant's next message waits for the answer.
    private void Answer(Line line, Member member, long number, Entry? entry)
    {
        if (line.Stage == Stage.Ended)
            return;
        line.Answer = () => Reply(line, member, number, entry);
        Flush(line);
    }

    // Made when it is sent. Someone who may not read the object any more learns the outcome only.
    private Packet Reply(Line line, Member member, long number, Entry? entry)
    {
        if (entry is null)
            return new Packet(Kind.Reply, Id: number, Outcome: Outcome.Unknown, Detail: Expired);
        Topic? topic = entry.Topic is { } asked && CanRead(asked, member.Name) ? asked : null;

        // Nobody is told to wait for a reading that they do not watch, or that their connection does not carry. Why it was
        // decided so is another matter: that goes by the right to read alone.
        long version = topic is not null && line.Shows(topic) && topic.Size <= line.MaxMessageBytes ? entry.Version : 0;
        var reply = new Packet(Kind.Reply, Id: number, Version: version, Order: entry.Order, Outcome: entry.Outcome,
            Detail: topic is not null || !entry.IsPrivate ? entry.Reason : null)
        {
            Source = topic is not null ? entry : null,
        };

        // The outcome is what counts, so it goes without a reason that is too long.
        return PacketFormat.Measure(reply) <= line.MaxMessageBytes ? reply : reply with { Detail = null };
    }

    // An answer that the connection has not taken yet can still be changed. It keeps its place and how the request went, and
    // loses what only someone who may read the object is told. The answers themselves say which objects that concerns: the
    // participant need not watch what they operate on, and is given the application's reason all the same.
    private void Redact(Line line)
    {
        HashSet<Topic>? hidden = null;
        line.Link.Revise(packet =>
        {
            if (packet.Source is Entry { Topic: { } topic })
                (hidden ??= []).Add(topic);
            return packet;
        });

        // The application is asked here, outside the link's lock.
        hidden?.RemoveWhere(topic => CanRead(topic, line.Participant));
        if (hidden is not { Count: > 0 })
            return;
        line.Link.Revise(packet => packet.Source is Entry entry && hidden.Contains(entry.Topic!)
            ? packet with { Version = 0, Detail = entry.IsPrivate ? null : packet.Detail, Source = null }
            : packet);
    }

    // The readings of an object that wait are not sent any more, so no answer that waits may ask for one.
    private static void AskForNoReading(Line line, string target) =>
        line.Link.Revise(packet => packet is { Version: > 0, Source: Entry entry } && entry.Topic!.Target == target
            ? packet with { Version = 0 }
            : packet);

    // Every record counts, so a participant too far behind to get them all is disconnected.
    private void Tell(Line line, Packet record)
    {
        if (line.Records.Count == 0 && Post(line, record))
            return;
        if (line.Stage == Stage.Ended)
            return;
        if (line.Records.Count >= _capacity)
            End(line, new IOException("The participant is too far behind."), ConnectionEnd.Behind);
        else
            line.Records.Add(record);
    }
}
