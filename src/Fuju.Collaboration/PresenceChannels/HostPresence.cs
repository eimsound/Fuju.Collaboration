namespace Fuju.Collaboration;

/// <summary>A host's sharing of presence, from <see cref="Host.SharePresence"/> until it is disposed.</summary>
public sealed class HostPresence : IDisposable
{
    private readonly Host _host;
    private readonly Participants _people;
    private readonly Func<string, string?> _nameOf;
    private readonly HostChannel<PresenceUpdate> _output;
    private readonly HostChannel<PresenceUpdate>[] _inputs;

    // The newest link to each participant who came through here and has not been taken out. One who is not connected has a
    // closed one. Used in the host's turns only, like the participants themselves.
    private readonly Dictionary<string, PresenceLink> _links = new(StringComparer.Ordinal);

    internal HostPresence(Host host, Participants people, Func<string, string?> nameOf)
    {
        (_host, _people, _nameOf) = (host, people, nameOf);
        _output = host.Open(PresenceChannel.Shared, PresenceChannel.Everybody, MayTakePart);
        _output.Subscribed += Connect;
        _output.Unsubscribed += Disconnect;
        _inputs = Array.ConvertAll(PresenceChannel.Own, target =>
            host.Open(PresenceChannel.Shared, target, canSubscribe: static _ => false, MayTakePart, Receive));
    }

    /// <summary>
    /// Asks again who may take part and who may see what, and takes back what is no longer permitted. Call it after each
    /// withdrawal, from any thread. Whoever may not take part any more is removed from the participants, also while they are
    /// not connected. Permitted again, they have to share their presence again.
    /// </summary>
    public void Refresh() => _host.RunInTurn(() =>
    {
        foreach (string id in _links.Keys.ToArray())
        {
            if (!MayTakePart(id))
                Remove(id);
        }

        _output.Refresh();
        _people.Refresh();
    });

    /// <summary>Stops sharing. The participants stay, marked as not connected.</summary>
    public void Dispose()
    {
        _ = _output.DisposeAsync().AsTask();
        foreach (HostChannel<PresenceUpdate> input in _inputs)
            _ = input.DisposeAsync().AsTask();
        _host.RunInTurn(() =>
        {
            foreach (PresenceLink link in _links.Values)
                link.Dispose();
            _links.Clear();
        });
    }

    // The person at the host is there without a connection, and nobody else can be them.
    private bool MayTakePart(string id) => id != _people.Local?.Id && _nameOf(id) is not null;

    private void Connect(string id)
    {
        if (_links.TryGetValue(id, out PresenceLink? earlier))
            earlier.Dispose(); // First of all: what it still says would go to the new subscription.
        if (_nameOf(id) is not { } name)
            return;
        Participant participant = _people.Find(id) ?? _people.Add(id, name);
        participant.Name = name;
        PresenceLink link = _links[id] = _people.ConnectTo(participant);
        var departures = new Dictionary<string, int>(StringComparer.Ordinal);
        link.Ready += Send;
        Send();

        void Send() => PresenceChannel.Drain(link, update =>
        {
            string who = update.Participant;
            int left = departures.GetValueOrDefault(who);
            if (!update.HasLeft)
            {
                _output.SendTo(id, update, Replacing((int)update.Part));
                return;
            }

            // That they left takes the place of everything of theirs that waits. What follows if they come back does not take
            // the place of this in turn: the other end has to hear it, or it would keep what they showed before.
            for (int part = 0; part < PresenceChannel.Own.Length; part++)
                _output.SendTo(id, update, Replacing(part));
            departures[who] = left + 1;

            string Replacing(int part) => $"{part}/{left}/{who}";
        });
    }

    private void Receive(string id, PresenceUpdate update)
    {
        if (_links.TryGetValue(id, out PresenceLink? link))
            link.Receive(update);
    }

    private void Disconnect(string id)
    {
        // The end of one subscription can be told after the beginning of the next.
        if (_output.Subscribers.Contains(id) || !_links.TryGetValue(id, out PresenceLink? link))
            return;
        link.Dispose();
        if (!MayTakePart(id))
            Remove(id);
    }

    private void Remove(string id)
    {
        if (_links.Remove(id, out PresenceLink? link))
            link.Dispose();
        if (_people.Find(id) is { } participant)
            _people.Remove(participant);
    }
}
