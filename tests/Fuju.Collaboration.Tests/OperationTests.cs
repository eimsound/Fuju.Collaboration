using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>What someone asks for, what the host does about it, and what everyone who may see the number learns of it.</summary>
[TestClass]
public sealed class OperationTests
{
    // Both presses are made by someone who still sees 0, so a host that was sent "make it 1" would end at 1. The final 2
    // alone would not show who pressed, or a press that was lost while another ran twice.
    [TestMethod]
    [DataRow("AB")]
    [DataRow("AA")]
    public async Task TwoPressesCountTwiceAndReachEachPersonInTheirOwnTime(string order)
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B", capacity: 1);
        Assert.AreEqual((0, 0), (a.Count.Value, b.Count.Value), "The number is there as soon as someone has joined.");

        b.Wire.ToGuest.Hold();
        Request first = a.Press(), second;
        if (order == "AB")
        {
            await room.Until(() => room.Ran.Items.Length == 1);
            second = b.Press();
        }
        else
        {
            second = a.Press();
        }
        await room.Until(() => a.Records.Items.Length == 2 && a.Sees(2));
        Assert.AreEqual((0, 0), (b.Records.Items.Length, b.Count.Value), "Nothing has reached B yet.");

        b.Wire.ToGuest.Release();
        await room.Until(() => b.Records.Items.Length == 2 && b.Sees(2));

        // The number may skip 1. Who did what, and in which order, is told to both in full.
        Invocation[] ran = room.Ran.Items;
        Assert.AreEqual(order, string.Concat(ran.Select(by => by.Actor)));
        Assert.IsGreaterThan(ran[0].Order, ran[1].Order);
        OperationRecord[] all = [.. ran.Select(by => RecordOf(by, Outcome.Applied))];
        CollectionAssert.AreEqual(all, a.Records.Items);
        CollectionAssert.AreEqual(all, b.Records.Items);
        Assert.AreEqual(2, room.Value);

        // Each press has its own answer, and only the one who pressed gets it.
        Receipt one = await Soon(first.Completion), two = await Soon(second.Completion);
        Assert.AreEqual((first.Number, Outcome.Applied, ran[0].Order), (one.Number, one.Outcome, one.Order));
        Assert.AreEqual((second.Number, Outcome.Applied, ran[1].Order), (two.Number, two.Outcome, two.Order));
        await room.Until(() => a.Receipts.Items.Length + b.Receipts.Items.Length == 2);
        CollectionAssert.AreEqual(order == "AB" ? new[] { one } : [one, two], a.Receipts.Items);
        CollectionAssert.AreEqual(order == "AB" ? new[] { two } : [], b.Receipts.Items);
    }

    // Adding alone cannot show this: there the newest number is also the largest. A knob on a device goes both ways.
    [TestMethod]
    public async Task TheNewestNumberIsShownWhicheverWayItWent()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");

        b.Wire.ToGuest.Hold();
        int before = a.Wire.ToGuest.Seen.Items.Length;
        room.Turn(7);
        await room.Until(() => a.Sees(7));
        byte[][] older = a.Wire.ToGuest.Seen.Items[before..];
        long version = a.Count.Version;
        room.Turn(3);
        await room.Until(() => a.Sees(3));
        Assert.IsGreaterThan(version, a.Count.Version);

        b.Wire.ToGuest.Release();
        await room.Until(() => b.Sees(3));

        // The 7 comes to A once more, late.
        foreach (byte[] message in older)
            await a.Wire.ToGuest.SendAsync(message);
        room.Turn(4);
        await room.Until(() => a.Sees(4) && b.Sees(4));
        CollectionAssert.AreEqual(new int?[] { 0, 7, 3, 4 }, a.Shown.Items);
        Assert.IsEmpty(a.Records.Items, "Nobody asked for any of it.");
    }

    [TestMethod]
    public async Task ARequestRunsOnceHoweverOftenItArrivesAndWhateverItThenSays()
    {
        await using var room = new CounterRoom();
        await using var elsewhere = new CounterRoom();
        Person a = await room.JoinAsync("A"), twin = await elsewhere.JoinAsync("A");

        // The twin's first press adds 5. In A's place it is A's request with something else in it.
        Request press = a.Press(), changed = twin.Press(5);
        Assert.AreEqual(press.Number, changed.Number);
        Receipt answer = await Soon(press.Completion);
        await Soon(changed.Completion);
        byte[] copy = a.Wire.ToHost.Seen.Items[^1], other = twin.Wire.ToHost.Seen.Items[^1];
        foreach (byte[] message in new[] { copy, other, copy })
            await a.Wire.ToHost.SendAsync(message);

        // A wire keeps its order: when the next press is answered, the copies have been dealt with.
        Receipt next = await Soon(a.Press().Completion);
        await room.Until(() => a.Sees(2) && a.Receipts.Items.Length >= 2);
        Assert.AreEqual((2, 2), (room.Value, room.Ran.Items.Length));
        CollectionAssert.AreEqual(new[] { answer, next }, a.Receipts.Items);
        Assert.AreEqual((Outcome.Applied, Outcome.Applied), (answer.Outcome, next.Outcome));
    }

    [TestMethod]
    public async Task ARefusalChangesNothingAndIsOnlyToldToWhoAsked()
    {
        await using var room = new CounterRoom { CanAdd = who => who != "B" };
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");

        Receipt denied = await Soon(b.Press().Completion);
        Assert.AreEqual(Outcome.Rejected, denied.Outcome);
        Assert.IsEmpty(room.Ran.Items, "Without permission the application is not even asked.");

        room.Rule = (_, _) => Decision.Reject("Not now.");
        Receipt refused = await Soon(a.Press().Completion);
        Assert.AreEqual((Outcome.Rejected, "Not now."), (refused.Outcome, refused.Reason));

        room.Rule = room.AddUp;
        await Soon(a.Press().Completion);
        await room.Until(() => a.Sees(1) && b.Sees(1) && a.Records.Items.Length > 0 && b.Records.Items.Length > 0);
        OperationRecord[] done = [RecordOf(room.Ran.Items[^1], Outcome.Applied)];
        CollectionAssert.AreEqual(done, a.Records.Items);
        CollectionAssert.AreEqual(done, b.Records.Items);
    }

    // At the limit nothing moves, so no newer reading is on its way and the answer must not have anyone wait for one.
    [TestMethod]
    public async Task APressAtTheLimitIsDoneWithTheNumberAlreadyShown()
    {
        await using var room = new CounterRoom();
        room.Rule = (_, amount) =>
        {
            int wanted = room.Value + amount;
            room.Value = Math.Min(wanted, 1);
            return room.Value == wanted ? Decision.Done : new Decision(Outcome.Applied, "At the limit.");
        };
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        long atZero = a.Count.Version;

        Receipt moved = await Soon(a.Press().Completion), stayed = await Soon(b.Press().Completion);
        Assert.IsGreaterThan(atZero, moved.RequiredVersion ?? 0, "The answer names the reading that shows the 1.");
        Assert.AreEqual((Outcome.Applied, "At the limit."), (stayed.Outcome, stayed.Reason));
        await room.Until(() => a.Sees(1) && b.Sees(1) && b.Records.Items.Length == 2);
        Assert.IsLessThanOrEqualTo(b.Count.Version, stayed.RequiredVersion ?? 0);
        Assert.AreEqual(1, room.Value);
    }

    [TestMethod]
    public async Task AFailureHalfwayShowsBothPeopleTheNumberItLeft()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        room.Rule = (by, amount) =>
        {
            room.AddUp(by, amount);
            throw new InvalidOperationException("/private/path");
        };

        Receipt broke = await Soon(a.Press().Completion);
        Assert.AreEqual(Outcome.Failed, broke.Outcome);
        Assert.DoesNotContain("private", broke.Reason ?? "", "The exception was written for the application, not for A.");
        await room.Until(() => a.Sees(1) && b.Sees(1) && a.Records.Items.Length == 1 && b.Records.Items.Length == 1);
        OperationRecord record = RecordOf(room.Ran.Items[0], Outcome.Failed);
        Assert.AreEqual((record, record), (a.Records.Items[0], b.Records.Items[0]));

        // The host goes on with the next one.
        room.Rule = room.AddUp;
        Assert.AreEqual(Outcome.Applied, (await Soon(b.Press().Completion)).Outcome);
        await room.Until(() => a.Sees(2) && b.Sees(2));
    }

    // The person at the host has no wire and waits for a turn like everyone else.
    [TestMethod]
    public async Task ThePersonAtTheHostTakesTurnsAndIsAskedForPermission()
    {
        await using var room = new CounterRoom();
        Person h = await room.JoinLocalAsync("H"), a = await room.JoinAsync("A");
        Request between = default;
        room.Rule = (by, amount) =>
        {
            // H presses while A's press is half done. If it ran at once, the last line would undo it.
            int before = room.Value;
            if (by.Actor == "A")
                between = h.Press();
            room.Value = before + amount;
            return Decision.Done;
        };

        await Soon(a.Press().Completion);
        Assert.AreEqual(Outcome.Applied, (await Soon(between.Completion)).Outcome);
        await room.Until(() => h.Sees(2) && a.Sees(2) && h.Records.Items.Length == 2 && a.Records.Items.Length == 2);
        CollectionAssert.AreEqual(new[] { "A", "H" }, h.Records.Items.Select(record => record.Invocation.Actor).ToArray());
        CollectionAssert.AreEqual(h.Records.Items, a.Records.Items);

        room.CanAdd = who => who != "H";
        Assert.AreEqual(Outcome.Rejected, (await Soon(h.Press().Completion)).Outcome);
        Assert.AreEqual((2, 2), (room.Value, room.Ran.Items.Length));
    }

    [TestMethod]
    public async Task WhoeverMayNoLongerLookSeesNothingUntilTheyMayAgain()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B", capacity: 1);

        // B is far behind when the permission goes. The wire has taken a few messages. Most of the ten records still wait
        // at the host, and are not sent any more.
        int joined = b.Wire.ToGuest.Seen.Items.Length;
        b.Wire.ToGuest.Hold();
        for (int press = 0; press < 10; press++)
            await Soon(a.Press().Completion);
        MayLook(who => who != "B");
        b.Wire.ToGuest.Release();
        await room.Until(() => b.Sees(null));
        Assert.IsFalse(b.Count.Available);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = b.Count.Value);
        Assert.IsLessThan(10, b.Wire.ToGuest.Seen.Items.Length - joined);

        // What happens meanwhile is not told, not even afterwards.
        int told = b.Records.Items.Length;
        await Soon(a.Press().Completion);
        MayLook(_ => true);
        await room.Until(() => b.Sees(11));
        Assert.AreEqual(told, b.Records.Items.Length);

        // Taken away and given back with the number unchanged, so there is no newer version to go by.
        MayLook(who => who != "B");
        await room.Until(() => b.Sees(null));
        MayLook(_ => true);
        await room.Until(() => b.Sees(11));
        await room.Until(() => a.Sees(11));
        Assert.DoesNotContain((int?)null, a.Shown.Items);

        void MayLook(Func<string, bool> rule)
        {
            room.CanRead = rule;
            room.Host.Refresh();
        }
    }

    // A's press takes the number out of A's sight, so the reading that would show the result never comes. What the
    // application says about the result is not for A any more either, nor is it for the next press, made without seeing.
    [TestMethod]
    public async Task APressThatEndsItsOwnersSightIsAnsweredWithTheOutcomeAlone()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A"), b = await room.JoinAsync("B");
        room.Rule = (by, amount) =>
        {
            room.CanRead = who => who != "A";
            room.AddUp(by, amount);
            return new Decision(Outcome.Applied, $"Now {room.Value}.");
        };

        for (int press = 0; press < 2; press++)
        {
            Receipt answer = await Soon(a.Press().Completion);
            Assert.AreEqual((Outcome.Applied, null, null), (answer.Outcome, answer.RequiredVersion, answer.Reason));
        }
        Assert.AreEqual("Now 3.", (await Soon(b.Press().Completion)).Reason);
        await room.Until(() => a.Sees(null) && b.Sees(3));
        CollectionAssert.AreEqual(new int?[] { 0, null }, a.Shown.Items);
        Assert.IsEmpty(a.Records.Items);
    }

    // A is far behind when the permission goes, and the answers to what A asked still wait at the host. They come as before,
    // each in its turn with how it went. What only someone who may look is told is taken out of them. On demand A watches
    // nothing here, and was told what the application says all the same.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnAnswerThatStillWaitsLosesWhatMayNoLongerBeSeen(bool onDemand)
    {
        await using var room = new CounterRoom();
        Person b = await room.JoinAsync("B");
        var wire = new Wire(room, capacity: 1);
        Task<Session> joining = onDemand ? Session.JoinOnDemandAsync(wire.Guest, Contract) : Session.JoinAsync(wire.Guest, Contract);
        await Soon(Task.WhenAll(room.Host.AcceptAsync(wire.Host, "A"), joining));
        await using Session a = await joining;
        room.Rule = (by, amount) =>
        {
            room.AddUp(by, amount);
            return new Decision(Outcome.Applied, $"Now {room.Value}.");
        };

        // The wire takes three messages and no more. What the host says after the first three presses waits.
        int joined = wire.ToGuest.Seen.Items.Length;
        wire.ToGuest.Hold();
        Request[] first = [Press(), Press(), Press()];
        await room.Until(() => room.Ran.Items.Length == 3 && wire.ToGuest.Seen.Items.Length > joined);
        await wire.ToHost.SendAsync(PacketFormat.Write(new Packet(Kind.Inspect, Id: first[0].Number)));
        Request nothing = a.Send("nothing", Add, Codecs.Int32, 1), last = Press();
        await room.Until(() => room.Ran.Items.Length == 4);
        Invocation[] ran = room.Ran.Items;

        // The host takes turns, so B's answer shows that it is done with what came before.
        await Soon(b.Press().Completion);
        room.CanRead = who => who != "A";
        room.Host.Refresh();
        await Soon(b.Press().Completion);
        wire.ToGuest.Release();

        Receipt answer = await Soon(last.Completion), refusal = await Soon(nothing.Completion);
        Assert.AreEqual((Outcome.Applied, null, null, ran[3].Order), (answer.Outcome, answer.RequiredVersion, answer.Reason, answer.Order));
        Assert.AreEqual((Outcome.Rejected, null), (refusal.Outcome, refusal.RequiredVersion));
        Assert.IsNotNull(refusal.Reason, "This one is the host's own, and for everyone.");

        Packet[] answers = [.. wire.ToGuest.Seen.Items.Select(message => PacketFormat.Read(message)).Where(packet => packet.Kind == Kind.Reply)];
        CollectionAssert.AreEqual(
            new[] { first[0], first[1], first[2], first[0], nothing, last }.Select(request => request.Number).ToArray(),
            answers.Select(packet => packet.Id).ToArray());
        Packet again = answers[3];
        Assert.AreEqual((Outcome.Applied, 0L, null, ran[0].Order), (again.Outcome, again.Version, again.Detail, again.Order));
        if (onDemand)
            Assert.AreEqual("Now 1.", answers[0].Detail, "That one had left the host while A was still permitted to look.");

        Request Press() => a.Send(Target, Add, Codecs.Int32, 1);
    }

    // A closes the window while the answers wait. No reading is coming that they could refer to, and what the application
    // says is still for A.
    [TestMethod]
    public async Task AnAnswerThatStillWaitsAsksForNoReadingThatNobodyWatches()
    {
        await using var room = new CounterRoom();
        var wire = new Wire(room, capacity: 1);
        Task<Session> joining = Session.JoinOnDemandAsync(wire.Guest, Contract);
        await Soon(Task.WhenAll(room.Host.AcceptAsync(wire.Host, "A"), joining));
        await using Session a = await joining;
        room.Rule = (by, amount) =>
        {
            room.AddUp(by, amount);
            return new Decision(Outcome.Applied, $"Now {room.Value}.");
        };
        Reading<int> window = a.Watch(Target, Codecs.Int32);
        await Soon(Press().Completion);

        wire.ToGuest.Hold();
        int before = Answers().Length;
        for (int press = 0; press < 4; press++)
            Press();
        window.Dispose();

        // The host takes A's messages in order, so it knows of the closed window when this one runs.
        Request last = Press();
        await room.Until(() => room.Ran.Items.Length == 6);
        wire.ToGuest.Release();
        Assert.AreEqual("Now 6.", (await Soon(last.Completion)).Reason);
        CollectionAssert.AreEqual(new[] { (0L, "Now 5."), (0L, "Now 6.") },
            Answers()[^2..].Select(packet => (packet.Version, packet.Detail!)).ToArray());
        Assert.HasCount(before + 5, Answers());

        Request Press() => a.Send(Target, Add, Codecs.Int32, 1);

        Packet[] Answers() =>
            [.. wire.ToGuest.Seen.Items.Select(message => PacketFormat.Read(message)).Where(packet => packet.Kind == Kind.Reply)];
    }
}
