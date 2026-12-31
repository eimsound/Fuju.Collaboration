namespace Fuju.Collaboration;

// Participants who choose what they are shown. They name the objects, which need not exist yet nor be theirs to read, and
// are told nothing in either case. What they may read is asked as for anyone else. What they do not watch is not sent to
// them, which says nothing about their rights: they may still operate on it, and learn how that went.
public sealed partial class Host
{
    // The open objects that a connection is to be told of, as far as the participant may read them.
    private Topic[] TopicsFor(Line line)
    {
        lock (_gate)
        {
            if (line.Watches is not { } watches)
                return _open ??= [.. _topics.Values];
            var topics = new List<Topic>(watches.Count);
            foreach (string target in watches.Keys)
            {
                if (_topics.TryGetValue(target, out Topic? topic))
                    topics.Add(topic);
            }
            return [.. topics];
        }
    }

    // An operation may have changed any object, and whoever has one of them hears of it before the answer. As long as
    // everyone connected chooses what they are shown, the objects that nobody watches need not be read for that: there may
    // be very many. They are read when someone asks for them.
    private void RefreshAfter(Topic operated)
    {
        Line[] lines = OpenLines();
        if (Array.Exists(lines, static line => line.Watches is null))
        {
            RefreshAll();
            return;
        }
        HashSet<Topic> topics = [operated];
        foreach (Line line in lines)
            topics.UnionWith(TopicsFor(line));
        foreach (Topic topic in topics)
            Sample(topic);
        Show();
        AskChannels();
    }

    // Reads objects that someone asks for now. Whoever else has them hears of what turns out to have changed.
    private void ReadAgain(Topic[] topics)
    {
        List<Topic> changed = [];
        foreach (Topic topic in topics)
        {
            long version = topic.Version;
            Sample(topic);
            if (topic.Version != version)
                changed.Add(topic);
        }
        if (changed.Count > 0)
            Show([.. changed]);
    }

    // The newest number for an object counts. Its readings, its end and the records of its operations carry it, so that the
    // other end can tell those that were sent for an earlier one. While the first picture is still on its way, the reading
    // comes after it.
    private void Watch(Line line, string target, long number)
    {
        Dictionary<string, long> watches = line.Watches!;
        if (watches.TryGetValue(target, out long earlier))
        {
            if (earlier >= number)
                return;
            Unwatch(line, target, earlier);
        }

        // The other end keeps to what it can name in one request to join, and says so to its application. It may tell of what
        // is new before it takes back what is old, so there is room for both. Beyond that it does not keep to anything.
        if (watches.Count >= 2 * ReadingSelection.Limit || line.WatchedLength + target.Length > 2L * line.MaxMessageBytes)
        {
            End(line, new InvalidOperationException($"'{line.Participant}' watches more readings than a connection may."), ConnectionEnd.BadMessage,
                "These are more readings than a connection may watch.");
            return;
        }
        watches.Add(target, number);
        line.WatchedLength += target.Length;
        Topic? topic;
        lock (_gate)
            _topics.TryGetValue(target, out topic);
        if (topic is null)
            return;
        ReadAgain([topic]);
        Look(line, topic);
        Flush(line);
    }

    // Nothing more is said of the object, and what still waits is not sent. That may make room for the rest, and the link says
    // so then.
    private void Unwatch(Line line, string target, long number)
    {
        Dictionary<string, long> watches = line.Watches!;
        if (watches.GetValueOrDefault(target) != number)
            return;
        watches.Remove(target);
        line.WatchedLength -= target.Length;

        Topic? topic;
        lock (_gate)
            _topics.TryGetValue(target, out topic);

        // It may have closed, and its end still have to be told.
        topic ??= line.Copies.Keys.FirstOrDefault(closed => closed.Target == target);
        if (topic is not null && line.Copies.Remove(topic, out Copy? copy) && copy.Due)
        {
            Topic[] others = [.. line.Due.Where(other => other != topic)];
            line.Due.Clear();
            foreach (Topic other in others)
                line.Due.Enqueue(other);
        }
        line.Records.RemoveAll(packet => packet.Target == target);
        line.Link.Discard(packet => packet.Target == target && packet.Kind is Kind.Reading or Kind.Removed or Kind.Record);
        AskForNoReading(line, target);
    }
}
