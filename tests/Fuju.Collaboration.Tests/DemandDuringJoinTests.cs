using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>A participant on demand who closes one window and opens another while their return is still under way.</summary>
[TestClass]
public sealed class DemandDuringJoinTests
{
    private const string Other = "other";

    // A watches the count, loses the wire and returns. The request to return has left, naming the count as what A watches,
    // and nothing of the host's answer has arrived when A closes that window and opens one on another number.
    [TestMethod]
    public async Task WhatIsWatchedMayChangeWhileAReturnIsUnderWay()
    {
        await using var room = new CounterRoom();
        int other = 10;
        room.Host.Expose(Other, Codecs.Int32, () => other, _ => true).On(Add, Codecs.Int32, _ => true, (_, amount) =>
        {
            other += amount;
            return Decision.Done;
        });
        room.Turn(4);

        var wire = new Wire(room);
        Task<Session> joining = Session.JoinOnDemandAsync(wire.Guest, Contract);
        await Soon(Task.WhenAll(room.Host.AcceptAsync(wire.Host, "A"), joining));
        await using Session session = await joining;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var losses = new Log<bool>();
        var records = new Log<OperationRecord>();
        var faults = new Log<Exception>();
        session.Disconnected += () =>
        {
            losses.Add(true);
            lost.TrySetResult();
        };
        session.Recorded += records.Add;
        session.Faulted += faults.Add;

        var count = new Viewer(session, Target);
        await count.ShowsAsync(4);
        await wire.CutAsync();
        await Soon(lost.Task, "the session to notice the loss");
        Assert.IsFalse(session.IsConnected);

        // Whatever the host answers sets out and does not arrive, so the session cannot have been told that it is ready.
        var back = new Wire(room);
        back.ToGuest.Hold();
        Task accepting = room.Host.AcceptAsync(back.Host, session.Participant);
        Task returning = session.ReconnectAsync(back.Guest);
        await room.Until(() => back.ToHost.Seen.Items.Length > 0);
        Packet request = PacketFormat.Read(back.ToHost.Seen.Items[0]);
        Assert.AreEqual(Kind.Join, request.Kind);
        Assert.IsGreaterThan(0, ReadingSelection.Read(request.Data ?? []).GetValueOrDefault(Target),
            "The request left while A watched the count.");
        Assert.IsFalse(returning.IsCompleted, "Nothing of the host's answer has arrived yet.");

        count.Dispose();
        using var second = new Viewer(session, Other);
        back.ToGuest.Release();
        await Soon(Task.WhenAll(accepting, returning));
        Assert.IsTrue(session.IsConnected);
        await second.ShowsAsync(10);

        // The count is nothing A watches any more. A press still runs, with no reading to wait for and no record of it.
        Receipt pressed = await ApplyAsync(session, Target);
        Assert.IsNull(pressed.RequiredVersion, "The host still takes A to watch the count.");
        Assert.AreEqual(5, room.Value);

        // The answer to the press is here, so whatever the host sent about it has set out before. The 4 it may have sent
        // was for the request to return, which named the count.
        Assert.IsEmpty(Received(back, Kind.Record, Target), "The host still tells A who pressed.");
        CollectionAssert.DoesNotContain(
            Received(back, Kind.Reading, Target).Select(reading => Codecs.Int32.Decode(reading.Data)).ToArray(), 5,
            "The host still sends A the count.");

        // What A does watch goes on as usual.
        Receipt added = await ApplyAsync(session, Other);
        await second.ShowsAsync(11);
        Assert.AreEqual(11, other);
        Assert.IsNotNull(added.RequiredVersion);
        Assert.IsTrue(second.Reading.TryRead(out _, out long version) && version >= added.RequiredVersion,
            "The reading that the receipt refers to has arrived.");
        CollectionAssert.AreEqual(new[] { Other }, records.Items.Select(record => record.Invocation.Target).ToArray(),
            "Only what A watches is recorded for A.");

        // A window that opens on the count again starts from the host's number, not from what the closed one last showed.
        using var again = new Viewer(session, Target);
        await again.ShowsAsync(5);
        CollectionAssert.DoesNotContain(again.Shown.Items, 4, "Something of the window that was closed was left behind.");

        Assert.IsTrue(session.IsConnected);
        Assert.HasCount(1, losses.Items, "The return held: no connection was lost a second time.");
        Assert.IsEmpty(faults.Items, "The session met an exception of its own.");
    }

    // B presses while A watches the count, and again after A has closed that window. A opens it anew before the host hears
    // of either, and before A hears of the presses: both were recorded for a subscription that has ended by then.
    [TestMethod]
    public async Task WhatWasPressedBeforeAWindowOpenedIsNotRecordedForIt()
    {
        await using var room = new CounterRoom();
        Person b = await room.JoinAsync("B");
        var wire = new Wire(room);
        Task<Session> joining = Session.JoinOnDemandAsync(wire.Guest, Contract);
        await Soon(Task.WhenAll(room.Host.AcceptAsync(wire.Host, "A"), joining));
        await using Session session = await joining;
        var records = new Log<OperationRecord>();
        session.Recorded += records.Add;
        var closed = new Viewer(session, Target);
        await closed.ShowsAsync(0);

        // Nothing arrives either way from here on, so the host goes on taking A to watch the count as before.
        wire.ToHost.Hold();
        wire.ToGuest.Hold();
        Assert.AreEqual(Outcome.Applied, (await Soon(b.Press().Completion)).Outcome);
        closed.Dispose();
        Assert.AreEqual(Outcome.Applied, (await Soon(b.Press().Completion)).Outcome);
        using var opened = new Viewer(session, Target);

        // What the host said of the presses arrives first. Once both records have set out the host cannot take them back,
        // and only then does it hear that A closed a window and opened one.
        wire.ToGuest.Release();
        await room.Until(() => Received(wire, Kind.Record, Target).Length == 2);
        wire.ToHost.Release();
        await opened.ShowsAsync(2);
        Assert.IsEmpty(records.Items, "A press from before the window opened was recorded for it.");

        // What is pressed from here on is recorded as usual.
        Receipt own = await ApplyAsync(session, Target);
        await opened.ShowsAsync(3);
        CollectionAssert.AreEqual(new[] { ("A", own.Number) },
            records.Items.Select(record => (record.Invocation.Actor, record.Invocation.Number)).ToArray());
    }

    // What has set out for A on a wire about one target, whether or not A made use of it.
    private static Packet[] Received(Wire wire, Kind kind, string target) =>
    [
        .. wire.ToGuest.Seen.Items.Select(message => PacketFormat.Read(message))
            .Where(packet => packet.Kind == kind && packet.Target == target),
    ];

    private static async Task<Receipt> ApplyAsync(Session who, string target)
    {
        Receipt receipt = await Soon(who.Send(target, Add, Codecs.Int32, 1).Completion);
        Assert.AreEqual(Outcome.Applied, receipt.Outcome, receipt.Reason);
        return receipt;
    }

    /// <summary>One window on a number, and what it has shown one after another; null while there was nothing to see.</summary>
    private sealed class Viewer : IDisposable
    {
        private readonly Lock _looking = new();
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Viewer(Session session, string target)
        {
            Reading = session.Watch(target, Codecs.Int32);
            Reading.Changed += Look;
            Look();
        }

        public Reading<int> Reading { get; }

        public Log<int?> Shown { get; } = new();

        public async Task ShowsAsync(int number)
        {
            while (true)
            {
                Task next = Volatile.Read(ref _next).Task; // Taken before looking, so that nothing in between is missed.
                if (Shown.Items is [.., var last] && last == number)
                    return;
                await Soon(next, $"a window to show {number}");
            }
        }

        public void Dispose() => Reading.Dispose();

        // One read gives the value or nothing: the session changes it on the threads its messages arrive on.
        private void Look()
        {
            lock (_looking)
            {
                int? now = Reading.TryRead(out int value, out _) ? value : null;
                if (Shown.Items is [.., var last] && last == now)
                    return;
                Shown.Add(now);
            }
            Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
        }
    }
}
