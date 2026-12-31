using System.Diagnostics;
using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>What becomes of presses, numbers and places at the host when a wire breaks.</summary>
[TestClass]
public sealed class ReconnectTests
{
    // A presses twice and the wire breaks. The first press ran and its answer was lost, the second never arrived, and B
    // pressed meanwhile: the 2 that A comes back to fits either press, so only the host can say what became of each.
    [TestMethod]
    public async Task AfterALossEachPressIsReportedAsItWentAndNoneRunsAgain()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        int joined = a.Wire.ToHost.Seen.Items.Length;

        a.Wire.ToGuest.Hold();
        Request ran = a.Press();
        await room.Until(() => room.Ran.Items.Length == 1);
        a.Wire.ToHost.Hold();
        Request lost = a.Press();
        await room.Until(() => a.Wire.ToHost.Seen.Items.Length == joined + 2);
        byte[][] copies = a.Wire.ToHost.Seen.Items[joined..];
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);

        // Without a connection A keeps the last number, and nothing is decided or put aside to be sent later.
        Assert.IsFalse(a.Session.IsConnected);
        Assert.AreEqual(0, a.Count.Value);
        Assert.IsFalse(ran.Completion.IsCompleted || lost.Completion.IsCompleted);
        Assert.AreEqual(Outcome.Rejected, (await Soon(a.Press().Completion)).Outcome);
        await Soon(b.Press().Completion);

        await room.ReturnAsync(a);
        Assert.IsTrue(a.Session.IsConnected);
        Assert.AreEqual(2, a.Count.Value);
        Receipt first = await Soon(ran.Completion), second = await Soon(lost.Completion);
        Assert.AreEqual((Outcome.Applied, room.Ran.Items[0].Order), (first.Outcome, first.Order));
        Assert.AreEqual(Outcome.Rejected, second.Outcome);

        // "It did not run" has to stay true: the press that was lost turns up now, with a copy of the one that ran.
        foreach (byte[] copy in copies)
            await a.Wire.ToHost.SendAsync(copy);
        Request next = a.Press();
        Assert.IsGreaterThan(lost.Number, next.Number);
        Assert.AreEqual(Outcome.Applied, (await Soon(next.Completion)).Outcome);
        await room.Until(() => a.Sees(3) && b.Sees(3) && a.Records.Items.Length > 0 && b.Records.Items.Length == 3);
        Invocation[] all = room.Ran.Items;
        CollectionAssert.AreEqual(
            new[] { ("A", ran.Number), ("B", 1L), ("A", next.Number) }, all.Select(by => (by.Actor, by.Number)).ToArray());

        // What A missed is not made up for: the disconnection marks the gap.
        CollectionAssert.AreEqual(new[] { RecordOf(all[2], Outcome.Applied) }, a.Records.Items);
    }

    // The network stalls, and A is back over another wire before anyone has noticed that the first is dead.
    [TestMethod]
    public async Task AReplacedWireCanNeitherPressNorTakeTheNewOneDown()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        Wire old = a.Wire;
        int joined = old.ToHost.Seen.Items.Length;
        old.ToGuest.Hold();
        old.ToHost.Hold();
        Request stuck = a.Press();
        await room.Until(() => old.ToHost.Seen.Items.Length == joined + 1);
        await Soon(b.Press().Completion);

        await room.ReturnAsync(a);
        Assert.AreEqual(Outcome.Rejected, (await Soon(stuck.Completion)).Outcome);

        // The host lets go of the old wire by itself: A's end of it is still held, so nothing tells the host that A left it.
        int losses = a.Losses.Items.Length;
        old.ToGuest.Release();
        await Soon(old.ToGuest.Ended, "the host to let go of the replaced wire");

        // Only now does the press that the old wire held come out.
        old.ToHost.Release();
        await Soon(old.ToHost.Ended, "the replaced wire to end");

        Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);
        await room.Until(() => a.Sees(2) && b.Sees(2));
        Assert.AreEqual("BA", string.Concat(room.Ran.Items.Select(by => by.Actor)));
        Assert.AreEqual((true, losses), (a.Session.IsConnected, a.Losses.Items.Length));
    }

    // Everyone in the room knows the name "A".
    [TestMethod]
    public async Task ANameAloneDoesNotTakeSomeonesPlace()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A");
        await room.RefuseAsync("A", wire => Session.JoinAsync(wire, Contract));
        Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);

        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);
        await room.RefuseAsync("A", wire => Session.JoinAsync(wire, Contract));
        await room.ReturnAsync(a);
        Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);
        Assert.AreEqual(2, room.Value);
    }

    // The host gave A's place up while A was away, and someone else has joined under the name since.
    [TestMethod]
    public async Task WhoeverLostTheirPlaceCannotReturnToTheOneWhoHasTheNameNow()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A");
        a.Wire.ToGuest.Hold();
        Request press = a.Press();
        await room.Until(() => room.Ran.Items.Length == 1);
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);

        room.Host.Forget("A");
        Person other = await room.JoinAsync("A");
        await room.RefuseAsync("A", wire => a.Session.ReconnectAsync(wire));
        Assert.AreEqual(Outcome.Unknown, (await Soon(press.Completion)).Outcome);

        // The first press of the one who has the name now is no copy of the first press made under it before.
        Request first = other.Press();
        Assert.AreEqual(press.Number, first.Number);
        Assert.AreEqual(Outcome.Applied, (await Soon(first.Completion)).Outcome);
        Assert.AreEqual((2, 2), (room.Value, room.Ran.Items.Length));
        Assert.IsEmpty(other.Losses.Items);
    }

    // The same contract, the same name and the same number of the press: a host that has started again must not take the
    // press for a new one, and has no way of knowing what became of it.
    [TestMethod]
    public async Task ANewHostNeitherRunsNorDecidesWhatTheOldOneWasAsked()
    {
        await using var before = new CounterRoom();
        await using var after = new CounterRoom();
        Person a = await before.JoinAsync("A");
        a.Wire.ToGuest.Hold();
        Request press = a.Press();
        await before.Until(() => before.Ran.Items.Length == 1);
        await a.Wire.CutAsync();
        await before.Until(() => a.Losses.Items.Length == 1);

        await after.RefuseAsync("A", wire => a.Session.ReconnectAsync(wire));
        Assert.AreEqual(Outcome.Unknown, (await Soon(press.Completion)).Outcome);
        Assert.IsFalse(a.Session.IsConnected);

        // A joins again as anyone would, and the count starts with what is pressed from now on.
        Person again = await after.JoinAsync("A");
        Assert.AreEqual(0, again.Count.Value);
        Assert.AreEqual(Outcome.Applied, (await Soon(again.Press().Completion)).Outcome);
        Assert.AreEqual((1, 1), (after.Value, after.Ran.Items.Length));
    }

    // The host keeps one result. That the older press ran must still be known, or its late copy would count again.
    [TestMethod]
    public async Task AResultThatIsNoLongerKeptIsUnknownAndItsPressStaysUsed()
    {
        await using var room = new CounterRoom(history: 1);
        Person a = await room.JoinAsync("A");
        int joined = a.Wire.ToHost.Seen.Items.Length;
        a.Wire.ToGuest.Hold();
        Request older = a.Press(), newer = a.Press();
        await room.Until(() => room.Ran.Items.Length == 2);
        byte[] copy = a.Wire.ToHost.Seen.Items[joined];
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);

        await room.ReturnAsync(a);
        Assert.AreEqual(Outcome.Unknown, (await Soon(older.Completion)).Outcome);
        Assert.AreEqual(Outcome.Applied, (await Soon(newer.Completion)).Outcome);

        await a.Wire.ToHost.SendAsync(copy);
        Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);
        Assert.AreEqual((3, 3), (room.Value, room.Ran.Items.Length));
    }

    // B's press ran, B did not hear of it, and may no longer look. The result still stands. The number it led to, which
    // the kept answer mentions, is not for B any more, and no reading is coming that B could wait for.
    [TestMethod]
    public async Task WhatWasTakenAwayMeanwhileIsGoneOnReturn()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        room.Rule = (by, amount) =>
        {
            room.AddUp(by, amount);
            return new Decision(Outcome.Applied, $"Now {room.Value}.");
        };
        b.Wire.ToGuest.Hold();
        Request press = b.Press();
        await room.Until(() => room.Ran.Items.Length == 1);
        await Soon(a.Press().Completion); // The host takes one press after the other: it is done with B's.
        await b.Wire.CutAsync();
        await room.Until(() => b.Losses.Items.Length == 1);
        Assert.AreEqual(0, b.Count.Value, "Until B is back, the last number stays.");

        room.CanRead = who => who != "B";
        room.Host.Refresh();
        await room.ReturnAsync(b);
        Assert.IsFalse(b.Count.Available);
        Receipt answer = await Soon(press.Completion);
        Assert.AreEqual((Outcome.Applied, null, null), (answer.Outcome, answer.RequiredVersion, answer.Reason));
    }

    // "Ready" lets someone in, so everything there is to see goes before it. Said too early it is only noticed when the
    // readings are slow to follow; the order in which the host sends them shows it every time.
    [TestMethod]
    public async Task TheHostSaysReadyAfterEverythingThereIsToSee()
    {
        await using var room = new CounterRoom();
        room.Host.Expose("second", Codecs.Int32, () => room.Value, _ => true);
        Kind[] first = [Kind.Welcome, Kind.Reading, Kind.Reading];

        Person a = await room.JoinAsync("A");
        CollectionAssert.AreEqual(first, BeforeReady());
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);
        await room.ReturnAsync(a);
        CollectionAssert.AreEqual(first, BeforeReady());

        Kind[] BeforeReady() => [.. a.Wire.ToGuest.Seen.Items
            .Select(message => PacketFormat.Read(message).Kind)
            .TakeWhile(kind => kind != Kind.Ready)];
    }

    // Four messages may wait for one person. There is more than that to see on joining, and more to ask on coming back.
    [TestMethod]
    public async Task AShortQueueStillCarriesAWholeJoinAndAWholeReturn()
    {
        string[] targets = [Target, "second", "third", "fourth", "fifth"];
        await using var room = new CounterRoom(capacity: 4);
        foreach (string target in targets[1..])
            room.Host.Expose(target, Codecs.Int32, () => room.Value, _ => true);
        Person a = await room.JoinAsync("A", capacity: 1);
        CollectionAssert.AreEqual(new[] { 0, 0, 0, 0, 0 }, Numbers());

        // The wire breaks somewhere among the presses. Which of them ran is for the host to say, and it has to be true.
        a.Wire.ToGuest.Hold();
        Request[] presses = [.. Enumerable.Range(0, 12).Select(_ => a.Press())];
        await room.Until(() => room.Ran.Items.Length > 0);
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);
        await room.ReturnAsync(a);

        var applied = new List<long>();
        foreach (Request press in presses)
        {
            Receipt answer = await Soon(press.Completion);
            if (answer.Outcome == Outcome.Applied)
                applied.Add(answer.Number);
            else
                Assert.AreEqual(Outcome.Rejected, answer.Outcome);
        }
        CollectionAssert.AreEqual(room.Ran.Items.Select(by => by.Number).ToArray(), applied);
        int now = applied.Count;
        CollectionAssert.AreEqual(new[] { now, now, now, now, now }, Numbers());

        int[] Numbers() => [.. targets.Select(target =>
        {
            using Reading<int> reading = a.Session.Watch(target, Codecs.Int32);
            return reading.Value;
        })];
    }

    // B stops reading while A goes on. The host may give B up, but not leave out records as if nothing were missing.
    [TestMethod]
    public async Task WhoeverFallsTooFarBehindIsDisconnectedRatherThanSkipped()
    {
        const int Presses = 100;
        await using var room = new CounterRoom(capacity: 16);
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B", capacity: 1);
        b.Wire.ToGuest.Hold();
        for (int press = 0; press < Presses; press++)
            Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);
        await room.Until(() => a.Records.Items.Length == Presses);

        b.Wire.ToGuest.Release();
        await room.Until(() => b.Losses.Items.Length == 1);
        Assert.AreEqual(ConnectionEnd.Behind, room.Host.ConnectionEndOf("B"));
        OperationRecord[] told = b.Records.Items;
        Assert.IsLessThan(Presses, told.Length);
        CollectionAssert.AreEqual(a.Records.Items[..told.Length], told);

        await room.ReturnAsync(b);
        Assert.AreEqual(Presses, b.Count.Value);
        Assert.AreEqual(Outcome.Applied, (await Soon(b.Press().Completion)).Outcome);
    }

    // The two ends of a connection learn of its end apart, and each says what it saw. What was sent stays out of the trace.
    [TestMethod]
    [DoNotParallelize]
    public async Task EitherEndSaysWhyAConnectionEndedAndQuotesNothingOfWhatWasSent()
    {
        const string Secret = "secret";
        byte[] bad = PacketFormat.Write(new Packet(Kind.Welcome, Secret));
        byte[] damaged = [.. bad, 1];
        using var trace = new StringWriter();
        using var listener = new TextWriterTraceListener(TextWriter.Synchronized(trace));
        Trace.Listeners.Add(listener);
        try
        {
            await using var room = new CounterRoom();
            CounterRoom.Log<Exception> hostFaults = room.ExpectFaults();
            Person a = await room.JoinAsync("A");
            var ends = new CounterRoom.Log<ConnectionEnd>();
            room.Host.Disconnected += who =>
            {
                ends.Add(room.Host.ConnectionEndOf(who));
                room.Pulse();
            };
            room.Host.Faulted += _ => room.Pulse();
            Assert.AreEqual(ConnectionEnd.None, a.Session.ConnectionEnd);
            Assert.AreEqual(ConnectionEnd.None, room.Host.ConnectionEndOf("A"));

            // The network goes.
            await a.Wire.CutAsync();
            await LostAsync(1);
            Assert.AreEqual(ConnectionEnd.Closed, a.Session.ConnectionEnd);
            Assert.AreEqual(ConnectionEnd.Closed, ends.Items[^1]);
            Assert.IsEmpty(hostFaults.Items);

            // Something that is no packet, and something that has no place.
            int lost = 1, faults = 0;
            foreach (byte[] message in new[] { damaged, bad })
            {
                await room.ReturnAsync(a);
                Assert.AreEqual(ConnectionEnd.None, a.Session.ConnectionEnd);
                Assert.AreEqual(ConnectionEnd.None, room.Host.ConnectionEndOf("A"));
                await a.Wire.ToHost.SendAsync(message);
                await LostAsync(++lost);
                Assert.AreEqual(ConnectionEnd.BadMessage, ends.Items[^1]);
                Assert.AreEqual(ConnectionEnd.Closed, a.Session.ConnectionEnd);
                await room.Until(() => hostFaults.Items.Length == faults + 1);
                faults++;

                await room.ReturnAsync(a);
                await a.Wire.ToGuest.SendAsync(message);
                await LostAsync(++lost);
                Assert.AreEqual(ConnectionEnd.BadMessage, a.Session.ConnectionEnd);
                Assert.AreEqual(ConnectionEnd.Closed, ends.Items[^1]);
            }

            // Whoever tries to return is told in the exception, and the session keeps it.
            var wire = new CounterRoom.Wire(room);
            Task returning = a.Session.ReconnectAsync(wire.Guest);
            await wire.ToGuest.SendAsync(damaged);
            IOException told = await Assert.ThrowsExactlyAsync<IOException>(() => CounterRoom.Soon(returning));
            Assert.IsInstanceOfType<InvalidDataException>(told.InnerException);
            Assert.AreEqual(ConnectionEnd.BadMessage, a.Session.ConnectionEnd);

            await room.ReturnAsync(a);
            room.Host.Forget("A");
            await LostAsync(lost + 1);
            Assert.AreEqual(ConnectionEnd.Ended, ends.Items[^1]);
            Assert.AreEqual(ConnectionEnd.Ended, room.Host.ConnectionEndOf("A"));

            Task LostAsync(int times) => room.Until(() => a.Losses.Items.Length == times && ends.Items.Length == times);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        string written = trace.ToString();
        StringAssert.Contains(written, "Fuju.Collaboration.Session: ");
        StringAssert.Contains(written, typeof(InvalidDataException).FullName);
        Assert.DoesNotContain(Secret, written);
    }
}
