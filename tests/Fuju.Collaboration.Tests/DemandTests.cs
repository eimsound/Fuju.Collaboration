using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>A participant who joined to be told only of what they watch, with the wire to them in view.</summary>
[TestClass]
public sealed class DemandTests
{
    [TestMethod]
    public async Task WindowsOnOneTargetShareASubscriptionThatEndsWithTheLast()
    {
        await using var room = new CounterRoom();
        await using Guest a = await Guest.JoinAsync(room, "A");
        Assert.IsEmpty(a.Received(Kind.Reading, Target));

        var first = new View(a.Session, Target);
        await first.ShowsAsync(0);
        var second = new View(a.Session, Target);
        await second.ShowsAsync(0);
        Assert.IsNotNull((await ApplyAsync(a.Session)).RequiredVersion);
        await first.ShowsAsync(1);
        await second.ShowsAsync(1);

        // The first window closes, and the second goes on.
        first.Dispose();
        await ApplyAsync(a.Session);
        await second.ShowsAsync(2);
        Assert.IsEmpty(a.Sent(Kind.Unwatch, Target));

        // With the second goes the subscription. A may still press, and there is no reading to wait for.
        second.Dispose();
        Assert.IsNull((await ApplyAsync(a.Session)).RequiredVersion);
        Assert.AreEqual(3, room.Value);

        long number = a.Sent(Kind.Watch, Target).Single().Id;
        Assert.IsGreaterThan(0, number);
        Assert.AreEqual(number, a.Sent(Kind.Unwatch, Target).Single().Id);
        CollectionAssert.AreEqual(new[] { number, number, number }, a.Received(Kind.Reading, Target).Select(reading => reading.Id).ToArray());
        Assert.HasCount(2, a.Received(Kind.Record, Target));
    }

    // The window closes and opens again while a reading is on its way, and the number has moved on by then.
    [TestMethod]
    public async Task ATargetWatchedAgainTakesNothingFromTheSubscriptionBefore()
    {
        await using var room = new CounterRoom();
        await using Guest a = await Guest.JoinAsync(room, "A");
        var closed = new View(a.Session, Target);
        await closed.ShowsAsync(0);

        a.Wire.ToGuest.Hold();
        Request seen = Press(a.Session);
        await room.Until(() => a.Received(Kind.Reading, Target).Length == 2);
        closed.Dispose();
        Request unseen = Press(a.Session);
        using var opened = new View(a.Session, Target);
        a.Wire.ToGuest.Release();

        await opened.ShowsAsync(2);
        CollectionAssert.DoesNotContain(opened.Shown.Items, 1);
        Assert.AreEqual(Outcome.Applied, (await Soon(seen.Completion)).Outcome);
        Assert.AreEqual(Outcome.Applied, (await Soon(unseen.Completion)).Outcome);

        long[] numbers = [.. a.Sent(Kind.Watch, Target).Select(watch => watch.Id)];
        Assert.HasCount(2, numbers);
        Assert.IsGreaterThan(0, numbers[1]);
        Assert.AreNotEqual(numbers[0], numbers[1]);
        CollectionAssert.AreEqual(
            new[] { numbers[0], numbers[0], numbers[1] }, a.Received(Kind.Reading, Target).Select(reading => reading.Id).ToArray());
    }

    [TestMethod]
    public async Task WhatNobodyWatchesIsNeitherReadNorSent()
    {
        await using var room = new CounterRoom();
        int other = 0, reads = 0;
        for (int i = 0; i < 3; i++)
        {
            room.Host.Expose($"other/{i}", Codecs.Int32, () =>
            {
                Interlocked.Increment(ref reads);
                return other;
            }, _ => true);
        }
        room.Rule = (by, amount) =>
        {
            other += amount;
            return room.AddUp(by, amount);
        };
        await using Guest a = await Guest.JoinAsync(room, "A");
        await using Session b = await Soon(room.Host.JoinLocalOnDemandAsync("B"));
        var records = new Log<OperationRecord>();
        b.Recorded += records.Add;
        using var number = new View(a.Session, Target);
        await number.ShowsAsync(0);

        // The first two presses only make sure that the host is done with the joining.
        int before = 0;
        for (int round = 0; round < 5; round++)
        {
            Assert.IsNotNull((await ApplyAsync(a.Session)).RequiredVersion);
            Assert.IsNull((await ApplyAsync(b)).RequiredVersion);
            if (round == 0)
                before = Volatile.Read(ref reads);
        }
        await number.ShowsAsync(10);
        Assert.AreEqual(before, Volatile.Read(ref reads));
        Assert.IsEmpty(records.Items);
        await room.Until(() => a.Received(Kind.Record, Target).Length == 10);

        // Nobody looked while it changed. Whoever does now sees it as it is.
        using var late = new View(a.Session, "other/0");
        await late.ShowsAsync(10);
        CollectionAssert.DoesNotContain(late.Shown.Items, 0);
        Assert.IsFalse(a.Received().Any(packet => packet.Target is "other/1" or "other/2"));
    }

    [TestMethod]
    public async Task AWatchWaitsForItsTargetAndOutlivesTheRightToReadIt()
    {
        await using var room = new CounterRoom();
        await using Guest a = await Guest.JoinAsync(room, "A");
        var view = new View(a.Session, "later");
        await ApplyAsync(a.Session); // The host has the watch by now.

        bool allowed = false;
        int value = 1;
        Publication<int> later = room.Host.Expose("later", Codecs.Int32, () => value, _ => allowed);
        await ApplyAsync(a.Session);
        CollectionAssert.AreEqual(new int?[] { null }, view.Shown.Items);

        allowed = true;
        later.Refresh();
        await view.ShowsAsync(1);

        // What happens while A may not look is not said, and there is nothing to ask for anew afterwards.
        allowed = false;
        later.Refresh();
        await view.ShowsAsync(null);
        value = 2;
        later.Refresh();
        await ApplyAsync(a.Session);
        Assert.HasCount(1, a.Received(Kind.Reading, "later"));
        allowed = true;
        later.Refresh();
        await view.ShowsAsync(2);

        later.Dispose();
        await view.ShowsAsync(null);
        long number = a.Sent(Kind.Watch, "later").Single().Id;
        CollectionAssert.AreEqual(
            new[] { (Kind.Reading, number), (Kind.Removed, number), (Kind.Reading, number), (Kind.Removed, number) },
            a.Received().Where(packet => packet.Target == "later").SkipWhile(packet => packet.Kind == Kind.Removed)
                .Select(packet => (packet.Kind, packet.Id)).ToArray());

        // Closed is closed, also for a new subscription.
        view.Dispose();
        using var again = new View(a.Session, "later");
        await ApplyAsync(a.Session);
        CollectionAssert.AreEqual(new int?[] { null }, again.Shown.Items);
        Assert.HasCount(2, a.Received(Kind.Reading, "later"));
    }

    [TestMethod]
    public async Task WhoReturnsHasWhatTheyWatchNowBeforeTheyCanGoOn()
    {
        await using var room = new CounterRoom();
        foreach (string target in new[] { "left", "opened" })
            room.Host.Expose(target, Codecs.Int32, () => room.Value, _ => true);
        Person b = await room.JoinLocalAsync("B");
        await using Guest a = await Guest.JoinAsync(room, "A");
        using var kept = new View(a.Session, Target);
        var left = new View(a.Session, "left");
        await kept.ShowsAsync(0);
        await left.ShowsAsync(0);

        // Without a connection one window closes, another opens, and the number moves on.
        await a.LoseAsync();
        left.Dispose();
        using var opened = new View(a.Session, "opened");
        await Soon(b.Press().Completion);

        await a.ReturnAsync(room);
        Assert.AreEqual((1, 1), (kept.Reading.Value, opened.Reading.Value));
        Packet[] received = a.Received();
        int ready = Array.FindIndex(received, packet => packet.Kind == Kind.Ready);
        CollectionAssert.AreEquivalent(
            new[] { Target, "opened" }, received[..ready].Where(packet => packet.Kind == Kind.Reading).Select(packet => packet.Target).ToArray());

        await Soon(b.Press().Completion);
        await kept.ShowsAsync(2);
        await opened.ShowsAsync(2);
        CollectionAssert.AreEqual(new int?[] { 0, 1, 2 }, kept.Shown.Items.SkipWhile(number => number is null).ToArray());
        Assert.IsFalse(a.Received().Any(packet => packet.Target == "left"));
    }

    // To return is to name all that is watched. Here there is room for either of two names and not for both, counted in bytes
    // and with what shows that it is A who returns.
    [TestMethod]
    public async Task AWatchThatCouldNotBeNamedOnReturnIsRefusedAndHarmsNothing()
    {
        string windows = new('\u7a97', 16), first = windows + "1", second = windows + "2";
        int width = PacketFormat.Write(new Packet(Kind.Join, Name: Contract, Detail: new string('0', 64),
            Data: ReadingSelection.Write(new Dictionary<string, long> { [first] = 1 }))).Length;
        await using var room = new CounterRoom();
        foreach (string target in new[] { first, second })
            room.Host.Expose(target, Codecs.Int32, () => room.Value, _ => true);
        Person b = await room.JoinLocalAsync("B");
        await using Guest a = await Guest.JoinAsync(room, "A", width);
        var kept = new View(a.Session, first);
        await kept.ShowsAsync(0);

        Assert.ThrowsExactly<InvalidOperationException>(() => a.Session.Watch(second, Codecs.Int32));
        await Soon(b.Press().Completion);
        await kept.ShowsAsync(1);
        Assert.IsEmpty(a.Sent(Kind.Watch, second));

        // The first window makes room for the second, also in the request to return, which fills the connection.
        kept.Dispose();
        using var other = new View(a.Session, second);
        await other.ShowsAsync(1);
        await a.LoseAsync();
        await Soon(b.Press().Completion);
        await a.ReturnAsync(room, width);
        Assert.AreEqual(2, other.Reading.Value);
        Assert.HasCount(width, a.Wire.ToHost.Seen.Items[0]);

        await Soon(b.Press().Completion);
        await other.ShowsAsync(3);
        Assert.IsFalse(a.Received().Any(packet => packet.Target == first));
    }

    private static Request Press(Session who) => who.Send(Target, Add, Codecs.Int32, 1);

    private static async Task<Receipt> ApplyAsync(Session who)
    {
        Receipt receipt = await Soon(Press(who).Completion);
        Assert.AreEqual(Outcome.Applied, receipt.Outcome, receipt.Reason);
        return receipt;
    }

    /// <summary>A participant on demand, and everything that passed on their wire.</summary>
    private sealed class Guest : IAsyncDisposable
    {
        private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Guest(Session session, Wire wire)
        {
            (Session, Wire) = (session, wire);
            session.Disconnected += () => _lost.TrySetResult();
        }

        public Session Session { get; }

        public Wire Wire { get; private set; }

        public static async Task<Guest> JoinAsync(CounterRoom room, string name, int maxMessageBytes = 1024 * 1024)
        {
            var wire = new Wire(room, maxMessageBytes: maxMessageBytes);
            Task<Session> joining = Session.JoinOnDemandAsync(wire.Guest, Contract);
            await Soon(Task.WhenAll(room.Host.AcceptAsync(wire.Host, name), joining));
            return new Guest(await joining, wire);
        }

        public async Task LoseAsync()
        {
            await Wire.CutAsync();
            await Soon(_lost.Task, "the session to notice the loss");
        }

        public async Task ReturnAsync(CounterRoom room, int maxMessageBytes = 1024 * 1024)
        {
            Wire = new Wire(room, maxMessageBytes: maxMessageBytes);
            Task returning = Session.ReconnectAsync(Wire.Guest);
            await Soon(Task.WhenAll(room.Host.AcceptAsync(Wire.Host, Session.Participant), returning));
        }

        public Packet[] Sent(Kind kind, string target) => Only(Read(Wire.ToHost), kind, target);

        public Packet[] Received(Kind kind, string target) => Only(Received(), kind, target);

        public Packet[] Received() => Read(Wire.ToGuest);

        public ValueTask DisposeAsync() => Session.DisposeAsync();

        private static Packet[] Read(Way way) => [.. way.Seen.Items.Select(message => PacketFormat.Read(message))];

        private static Packet[] Only(Packet[] packets, Kind kind, string target) =>
            [.. packets.Where(packet => packet.Kind == kind && packet.Target == target)];
    }

    /// <summary>One window on a target, and the numbers it has shown one after another; null while there was nothing to see.</summary>
    private sealed class View : IDisposable
    {
        private readonly Lock _looking = new();
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public View(Session session, string target)
        {
            Reading = session.Watch(target, Codecs.Int32);
            Reading.Changed += Look;
            Look();
        }

        public Reading<int> Reading { get; }

        public Log<int?> Shown { get; } = new();

        public async Task ShowsAsync(int? number)
        {
            while (true)
            {
                Task next = Volatile.Read(ref _next).Task; // Taken before looking, so that nothing in between is missed.
                if (Shown.Items is [.., var last] && last == number)
                    return;
                await Soon(next, $"a window to show {number?.ToString() ?? "nothing"}");
            }
        }

        public void Dispose() => Reading.Dispose();

        private void Look()
        {
            lock (_looking)
            {
                int? now = Reading.Available ? Reading.Value : null;
                if (Shown.Items is [.., var last] && last == now)
                    return;
                Shown.Add(now);
            }
            Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
        }
    }
}
