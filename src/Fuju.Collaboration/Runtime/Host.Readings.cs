namespace Fuju.Collaboration;

// What each participant has been given of each object, and what is still to say. The host keeps the current value only: a
// message is made when there is room for it, from what the participant may read at that moment.
public sealed partial class Host
{
    private readonly List<Topic> _closing = [];
    private Topic[]? _open;

    // One exposed object. Its version counts the changes of the encoded value, from 1.
    internal sealed class Topic(string target, string format, Func<byte[]> read, Func<string, bool> canRead)
    {
        public readonly string Target = target;
        public readonly string Format = format;
        public readonly Func<byte[]> Read = read;
        public readonly Func<string, bool> CanRead = canRead;
        public readonly Dictionary<string, Operation> Operations = new(StringComparer.Ordinal);
        public readonly List<Observation> Observations = [];
        public byte[]? Data;
        public long Version;

        // How long the message is that tells the value.
        public long Size;
        public volatile bool Closed;
        public bool Renewing;
    }

    // What one connection was given of one object. Version is 0 while the participant should have none of it.
    private sealed class Copy(long number)
    {
        // The number the participant watches the object under, and 0 for one who is shown everything.
        public readonly long Number = number;
        public long Version;

        // A reading has gone out, so that taking the object away has to be said.
        public bool Told;

        // It still has to be said, before anything newer.
        public bool Withdrawn;

        // The object is in the connection's list of things to say.
        public bool Due;

        // The participant may read it and is without it, since it is longer than the connection carries.
        public bool TooLong;

        // Records of its operations may be waiting.
        public bool HasRecords;
    }

    internal void Renew(Topic topic)
    {
        lock (_gate)
        {
            if (_disposed || topic.Closed || topic.Renewing)
                return;
            topic.Renewing = true;
        }
        Enter(() =>
        {
            lock (_gate)
                topic.Renewing = false;
            Sample(topic);
            Show([topic]);
        });
    }

    internal void Close(Topic topic)
    {
        Observation[] observations;
        lock (_gate)
        {
            if (topic.Closed)
                return;
            topic.Closed = true;
            _topics.Remove(topic.Target);
            _open = null;
            _closing.Add(topic);
            observations = [.. topic.Observations];
            topic.Observations.Clear();
        }
        foreach (Observation observation in observations)
            observation.End();
        Enter(() => Show([]));
    }

    private void RefreshAll()
    {
        Topic[] topics;
        lock (_gate)
        {
            _refreshing = false;
            topics = _open ??= [.. _topics.Values];
        }
        foreach (Topic topic in topics)
            Sample(topic);
        Show();
        AskChannels();
    }

    private void AskChannels()
    {
        try
        {
            RefreshChannels();
        }
        catch (Exception exception)
        {
            Report(exception);
        }
    }

    // Tells everyone what these objects are now, or all that they are shown, and that the ones closed since the last time are
    // gone.
    private void Show(Topic[]? topics = null)
    {
        Topic[] closed;
        lock (_gate)
        {
            closed = [.. _closing];
            _closing.Clear();
        }
        foreach (Line line in OpenLines())
        {
            Redact(line);
            foreach (Topic topic in closed)
                Look(line, topic);
            foreach (Topic topic in topics ?? TopicsFor(line))
                Look(line, topic);
            Flush(line);
        }
    }

    // Returns the version of the value as it is now. A value that cannot be read keeps its last version, which says nothing
    // about now: the result is 0 then, and for an object that has closed.
    private long Sample(Topic topic)
    {
        if (topic.Closed)
            return 0;
        byte[] data;
        try
        {
            data = topic.Read();
        }
        catch (Exception exception)
        {
            Report(exception);
            return 0;
        }
        if (topic.Data is not { } last || !last.AsSpan().SequenceEqual(data))
        {
            topic.Data = data;
            topic.Version++;
            topic.Size = PacketFormat.Measure(ReadingOf(topic, 0));
        }
        return topic.Closed ? 0 : topic.Version;
    }

    private bool CanRead(Topic topic, string participant) =>
        !topic.Closed && topic.Version > 0 && Permits(topic.CanRead, participant);

    private static Packet ReadingOf(Topic topic, long number) =>
        new(Kind.Reading, topic.Target, topic.Format, Id: number, Version: topic.Version, Data: topic.Data);

    // Everything a participant is shown and may read, as it is at this moment. It may take a while to send. What changes
    // meanwhile follows it, so that the participant never sees a mixture of two moments as their first picture.
    private void Load(Line line)
    {
        foreach (Topic topic in TopicsFor(line))
        {
            if (!CanRead(topic, line.Participant))
                continue;
            Copy copy = CopyFor(line, topic);
            if (!Fits(line, topic, copy))
                continue;
            copy.Version = topic.Version;
            line.First.Enqueue(KeyValuePair.Create(topic, ReadingOf(topic, copy.Number)));
        }
    }

    private static Copy CopyFor(Line line, Topic topic)
    {
        var copy = new Copy(line.Watches is { } watches ? watches[topic.Target] : 0);
        line.Copies.Add(topic, copy);
        return copy;
    }

    // A value that is too long for one connection is no reason to end it: another value may fit, and a participant who was
    // turned away for it could never return. They go without the object meanwhile. That is reported when it begins.
    private bool Fits(Line line, Topic topic, Copy copy)
    {
        bool known = copy.TooLong;
        copy.TooLong = topic.Size > line.MaxMessageBytes;
        if (copy.TooLong && !known)
        {
            Report(new InvalidOperationException($"The reading of '{topic.Target}' takes {topic.Size} bytes, and the connection to " +
                $"'{line.Participant}' carries {line.MaxMessageBytes}. They are without it until it is shorter."));
        }
        return !copy.TooLong;
    }

    // Decides what one participant has to hear about one object. What they should have no more is taken out of the queue at
    // once, before the withdrawal and before anything newer.
    private void Look(Line line, Topic topic)
    {
        if (!line.Shows(topic))
            return;
        line.Copies.TryGetValue(topic, out Copy? copy);
        bool readable = CanRead(topic, line.Participant);
        if (readable && (line.Stage == Stage.Loading || copy?.Version == topic.Version))
            return;
        if (copy is null)
        {
            if (!readable)
                return;
            copy = CopyFor(line, topic);
        }
        if (!readable)
            DropRecords(line, topic, copy);
        if (!readable || !Fits(line, topic, copy))
        {
            if (copy.Version == 0)
            {
                if (topic.Closed && !copy.Due)
                    line.Copies.Remove(topic);
                return;
            }
            Withdraw(line, topic, copy);
        }
        if (copy.Due)
            return;
        copy.Due = true;
        line.Due.Enqueue(topic);
    }

    private static void Withdraw(Line line, Topic topic, Copy copy)
    {
        string target = topic.Target;
        line.Link.Discard(packet => packet.Kind == Kind.Reading && packet.Target == target);
        AskForNoReading(line, target);
        copy.Version = 0;
        copy.Withdrawn = copy.Told;
    }

    // Records that wait are lost with the right to read the object, also for someone who has no reading of it just then.
    // When it was closed, those who may know still get them.
    private void DropRecords(Line line, Topic topic, Copy copy)
    {
        if (!copy.HasRecords || Permits(topic.CanRead, line.Participant))
            return;
        copy.HasRecords = false;
        string target = topic.Target;
        line.Link.Discard(packet => packet.Kind == Kind.Record && packet.Target == target);
        line.Records.RemoveAll(packet => packet.Target == target);
    }

    // Says what there is to say while there is room. The rest follows when the connection has sent something.
    private void Flush(Line line)
    {
        while (line.First.TryPeek(out KeyValuePair<Topic, Packet> first))
        {
            // It may have waited, so the right is asked about again. Nothing newer may take its place in the queue: that
            // would put a later moment into the first picture.
            Look(line, first.Key);
            if (line.Copies.TryGetValue(first.Key, out Copy? copy) && copy.Version > 0)
            {
                if (!Post(line, first.Value))
                    return;
                copy.Told = true;
            }
            line.First.Dequeue();
        }
        while (line.Records.Count > 0)
        {
            if (!Post(line, line.Records[0]))
                return;
            line.Records.RemoveAt(0);
        }
        if (!Deliver(line))
            return;
        if (line.Stage == Stage.Loading)
        {
            // What was sent at the start may have been withdrawn since. It is taken back before the picture is shown.
            foreach (Topic topic in line.Copies.Keys)
                Look(line, topic);
            if (!Deliver(line) || !Post(line, new Packet(Kind.Ready)))
                return;
            bool accepted;
            lock (_gate)
            {
                if (_disposed || line.Stage != Stage.Loading)
                    return;
                accepted = line.Accepted.TrySetResult();
                if (accepted)
                    line.Stage = Stage.Ready;
            }
            if (!accepted)
            {
                // The application gave up waiting at the last moment.
                End(line, new OperationCanceledException(), ConnectionEnd.Left);
                return;
            }
            foreach (Topic topic in TopicsFor(line))
                Look(line, topic);
            if (!Deliver(line))
                return;
        }
        if (line.Answer is { } answer && Post(line, answer()))
        {
            line.Answer = null;
            line.Handled();
        }
    }

    // Sends what is due. False when some of it has to wait.
    private bool Deliver(Line line)
    {
        while (line.Due.TryPeek(out Topic? topic))
        {
            Copy copy = line.Copies[topic];
            bool readable = CanRead(topic, line.Participant);
            if (!readable)
                DropRecords(line, topic, copy);
            if (!readable && copy.Version > 0)
                Withdraw(line, topic, copy);
            if (copy.Withdrawn)
            {
                if (!Post(line, new Packet(Kind.Removed, topic.Target, Id: copy.Number, Version: topic.Version)))
                    return false;
                copy.Withdrawn = false;
                copy.Told = false;
            }
            if (readable && !copy.TooLong && line.Stage == Stage.Ready && copy.Version != topic.Version)
            {
                if (!Post(line, ReadingOf(topic, copy.Number), latest: true))
                    return false;
                copy.Version = topic.Version;
                copy.Told = true;
            }
            copy.Due = false;
            line.Due.Dequeue();

            // One that was closed after it was found readable has just been sent. Its end is still to be told.
            if (!readable && topic.Closed)
                line.Copies.Remove(topic);
        }
        return true;
    }

    // False when the packet did not go. The link says when it has room again, or that it has ended.
    private bool Post(Line line, Packet packet, bool latest = false)
    {
        if (line.Stage == Stage.Ended)
            return false;
        if (line.Link.Post(packet, latest))
            return true;
        if (PacketFormat.Measure(packet) > line.MaxMessageBytes)
        {
            // It would never go, and leaving it out would show the participant something else than the host has. Readings do
            // not come this far, so it is a matter of the names in it.
            End(line, new InvalidOperationException(packet.Target.Length > 0
                ? $"The message about '{packet.Target}' is longer than the connection to '{line.Participant}' carries."
                : $"A message is longer than the connection to '{line.Participant}' carries."), ConnectionEnd.Failed,
                "The content is longer than the connection carries.");
        }
        return false;
    }
}
