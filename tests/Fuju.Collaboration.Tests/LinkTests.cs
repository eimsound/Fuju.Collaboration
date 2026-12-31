using System.Threading.Channels;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// What a link does with its packets: over the pair in memory, and over a connection that takes a message only when the
/// test lets it, so that a test knows which packet the connection has and which ones wait.
/// </summary>
[TestClass]
public sealed class LinkTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // ---- The format ----

    [TestMethod]
    public async Task EveryPacketArrivesAsItWasAndInOrder()
    {
        var sent = new List<Packet>();
        foreach (Kind kind in Enum.GetValues<Kind>())
            sent.Add(new Packet(kind, $"target {sent.Count}", Id: sent.Count));
        foreach (Outcome outcome in Enum.GetValues<Outcome>())
            sent.Add(new Packet(Kind.Reply, Id: sent.Count, Outcome: outcome));
        sent.Add(new Packet(Kind.Reading, "音轨 🎚", "gäin", "A", long.MinValue, long.MaxValue, -1, Outcome.Failed, "why", [0, 255]));
        // An empty value is a value. None at all is something else.
        sent.Add(new Packet(Kind.Reading, "x", Detail: "", Data: []));
        sent.Add(new Packet(Kind.Reading, "x", Detail: null, Data: null));

        (IConnection here, IConnection there) = Connections.Pair(capacity: 2);
        var arrived = new End();
        await using var receiver = new Link(there, 1, arrived.Receive, arrived.Close);
        await using var sender = new Link(here, sent.Count, _ => default, () => { });
        foreach (Packet packet in sent)
            Assert.IsTrue(sender.Post(packet));
        receiver.Start();
        sender.Start();

        foreach (Packet expected in sent)
        {
            Packet actual = await arrived.NextAsync();
            Assert.AreEqual(expected with { Data = null }, actual with { Data = null });
            CollectionAssert.AreEqual(expected.Data, actual.Data);
        }
    }

    [TestMethod]
    public void AMessageThatWasCutJoinedOrDamagedIsNotAPacket()
    {
        byte[] good = PacketFormat.Write(new Packet(Kind.Reading, "x", "n", "a", 1, 2, 3, Outcome.Applied, "why", [1, 2]));
        Assert.AreEqual("why", PacketFormat.Read(good).Detail);

        for (int length = 0; length < good.Length; length++)
            Refused(good.AsSpan(0, length).ToArray(), $"cut to {length} bytes");
        Refused([.. good, .. good], "two in one");
        Refused(With(0, 1), "another version of the format");
        Refused(With(1, 200), "an unknown kind");
        Refused(With(2, 200), "an unknown outcome");
        Refused(With(27, 0xFF, 0xFF, 0xFF, 0xFF), "no target");
        Refused(With(27, 0xFE, 0xFF, 0xFF, 0xFF), "a negative length");
        Refused(With(27, 0xFF, 0xFF, 0xFF, 0x7F), "a length beyond the message");
        Refused(With(31, 0xFF), "text that is not UTF-8");

        byte[] With(int at, params byte[] bytes)
        {
            byte[] damaged = [.. good];
            bytes.CopyTo(damaged, at);
            return damaged;
        }

        static void Refused(byte[] message, string what) =>
            Assert.ThrowsExactly<InvalidDataException>(() => PacketFormat.Read(message), what);
    }

    [TestMethod]
    public void PiecesMakeNothingButAMessageOfTheApplication()
    {
        const byte First = PacketCutter.First, Middle = PacketCutter.Middle, Last = PacketCutter.Last;
        byte[] message = PacketFormat.Write(new Packet(Kind.Message, "x", Data: new byte[100]));
        byte[] begin = [First, .. message.AsSpan(0, 50)], end = [Last, .. message.AsSpan(50)];
        Assert.AreEqual("x", Joined(begin, end)?.Target);
        Assert.AreEqual("x", Joined([First, 1, 2, 3], [Middle, 4], begin, end)?.Target, "The first one was taken back.");
        Assert.IsNull(Joined(begin));

        Refused("an end without a beginning", end);
        Refused("a middle without a beginning", [Middle, 1]);
        Refused("a middle after the end", begin, end, [Middle, 1]);
        Refused("nothing in the first piece", [First], end);
        Refused("nothing in a later piece", begin, [Middle]);
        Refused("half of it", begin, [Last, 0]);
        Refused("more than the connection's longest message", begin, [Middle, .. new byte[100]], [Middle, .. new byte[51]]);
        foreach (Kind kind in Enum.GetValues<Kind>())
        {
            if (kind == Kind.Message)
                continue;
            // Published with data, it would be a message of the application. Without any it is the host's answer.
            byte[] other = PacketFormat.Write(new Packet(kind, "x", Data: kind == Kind.Publish ? null : [1]));
            Refused(kind.ToString(), [First, .. other.AsSpan(0, 9)], [Last, .. other.AsSpan(9)]);
        }

        static void Refused(string what, params byte[][] pieces) =>
            Assert.ThrowsExactly<InvalidDataException>(() => Joined(pieces), what);

        static Packet? Joined(params byte[][] pieces)
        {
            var joiner = new PacketJoiner(maxMessageBytes: 200);
            Packet? packet = null;
            foreach (byte[] piece in pieces)
                packet = joiner.Add(piece);
            return packet;
        }
    }

    // ---- The backlog ----

    [TestMethod]
    public async Task ASlowReceiverFillsOnlyItsOwnBacklog()
    {
        var slow = new HeldConnection();
        var fast = new HeldConnection();
        await using Link slowLink = Started(slow, capacity: 3);
        await using Link fastLink = Started(fast, capacity: 3);

        // The connection has the first packet and has not taken it over yet, so it counts as well.
        for (int id = 1; id <= 6; id++)
        {
            Assert.AreEqual(id <= 3, slowLink.Post(Record(id)), $"Packet {id} for the slow one.");
            Assert.IsTrue(fastLink.Post(Record(id)), $"Packet {id} for the fast one.");
            fast.Let();
            Assert.AreEqual(id, (await fast.NextAsync()).Id);
        }

        Assert.AreEqual(1, (await slow.NextAsync()).Id);
        slow.Let();
        Assert.AreEqual(2, (await slow.NextAsync()).Id);
        Assert.IsTrue(slowLink.Post(Record(7)));
        Assert.IsFalse(slowLink.Post(Record(8)));
        slow.Let(3);
        Assert.AreEqual(3, (await slow.NextAsync()).Id);
        Assert.AreEqual(7, (await slow.NextAsync()).Id);
    }

    [TestMethod]
    public async Task TheBacklogHoldsTheBytesOfFourOfTheLongestMessages()
    {
        var connection = new HeldConnection(maxMessageBytes: 1000);
        await using Link link = Started(connection, capacity: 100);
        Packet longest = Message(1, 1000), shortest = Message(1, 100);

        Assert.IsFalse(link.Post(Message(1, 1001)), "No connection takes this one.");
        for (int i = 0; i < 4; i++)
            Assert.IsTrue(link.Post(longest));
        Assert.IsFalse(link.Post(shortest));
        Assert.IsTrue(link.Post(Record(1)), "The link's own packets have room of their own.");

        connection.Let(2);
        for (int i = 0; i < 3; i++)
            await connection.NextAsync();
        Assert.IsTrue(link.Post(shortest));
        Assert.IsFalse(link.Post(longest));
        connection.Let(10);
    }

    [TestMethod]
    public async Task ARefusalForWantOfRoomIsAlwaysFollowedByWordOfRoom()
    {
        // Every way of making room: one word for two refusals, and none for room that nobody missed.
        var connection = new HeldConnection(maxMessageBytes: 1000);
        var owner = new Lock();
        int words = 0;
        await using var link = new Link(connection, 10, _ => default, () => { }, () => { lock (owner) words++; });
        link.Start();
        async Task IsToldAsync(Action makeRoom)
        {
            int before = words;
            Assert.IsFalse(link.Post(Message(0, 1000)));
            Assert.IsFalse(link.Post(Message(0, 1000)));
            lock (owner)
            {
                makeRoom();
                Assert.AreEqual(before, words, "Not inside the call.");
            }

            await UntilAsync(() => Volatile.Read(ref words) == before + 1);
        }

        for (int id = 1; id <= 4; id++)
            Assert.IsTrue(link.Post(Message(id, 1000), latest: true));
        Assert.AreEqual(1, (await connection.NextAsync()).Id);
        await IsToldAsync(() => connection.Let());
        Assert.IsTrue(link.Post(Message(5, 1000)));
        await IsToldAsync(() => link.Discard(packet => packet.Id == 3));
        Assert.IsTrue(link.Post(Message(6, 1000)));
        await IsToldAsync(() => link.Post(Message(4, 100), latest: true));
        Assert.IsTrue(link.Post(Message(7, 100)));
        connection.Let(10);
        foreach (int id in (int[])[2, 4, 5, 6, 7])
            Assert.AreEqual(id, (await connection.NextAsync()).Id);

        // With room for a single packet, each one is refused while the one before it is being taken over, and nothing but
        // the word gets it sent.
        const int Packets = 20_000;
        (IConnection here, IConnection there) = Connections.Pair();
        int posted = 0, arrived = 0;
        Link sender = null!;
        void PostTheRest()
        {
            lock (owner)
            {
                while (posted < Packets && sender.Post(Record(posted)))
                    posted++;
            }
        }

        await using var receiver = new Link(there, 1, packet => { arrived += packet.Id == arrived ? 1 : 0; return default; }, () => { });
        receiver.Start();
        sender = new Link(here, 1, _ => default, () => { }, PostTheRest);
        sender.Start();
        PostTheRest();
        await UntilAsync(() => Volatile.Read(ref arrived) == Packets);
        await sender.DisposeAsync();
        Assert.AreEqual(3, Volatile.Read(ref words), "One notification per pair of refusals.");
    }

    [TestMethod]
    public async Task TheLatestValueTakesThePlaceOfTheOneThatWaits()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 5);
        Assert.IsTrue(link.Post(Reading("a", 1), latest: true));
        Assert.AreEqual(1, (await connection.NextAsync()).Version);

        // The connection has version 1, so version 2 waits. The other packets keep their order around it.
        Assert.IsTrue(link.Post(Reading("a", 2), latest: true));
        Assert.IsTrue(link.Post(new Packet(Kind.Reply, "a", Id: 1)));
        Assert.IsTrue(link.Post(Reading("b", 1), latest: true));
        Assert.IsTrue(link.Post(Reading("a", 3), latest: true));
        Assert.IsTrue(link.Post(Record(1)));
        Assert.IsFalse(link.Post(Record(2)));
        Assert.IsTrue(link.Post(Reading("a", 4), latest: true), "It needs no room of its own.");

        connection.Let(5);
        Assert.AreEqual(Reading("a", 4), await connection.NextAsync());
        Assert.AreEqual(Kind.Reply, (await connection.NextAsync()).Kind);
        Assert.AreEqual(Reading("b", 1), await connection.NextAsync());
        Assert.AreEqual(Kind.Record, (await connection.NextAsync()).Kind);
    }

    [TestMethod]
    public async Task OnlyTheSameValueIsSuperseded()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 20);
        var value = new Packet(Kind.Message, "t", "n", "a", 1, Version: 1);
        Packet[] others =
        [
            value with { Kind = Kind.Publish }, value with { Target = "u" }, value with { Name = "m" },
            value with { Actor = "b" }, value with { Id = 2 },
        ];
        link.Post(Record(0));
        // The first was posted to arrive in any case, so the second does not replace it.
        Post(value, latest: false);
        Post(value with { Version = 2 });
        foreach (Packet other in others)
            Post(other);
        Post(value with { Version = 3 });

        connection.Let(20);
        foreach (Packet expected in (Packet[])[Record(0), value, value with { Version = 3 }, .. others])
            Assert.AreEqual(expected, await connection.NextAsync() with { Data = null });

        void Post(Packet packet, bool latest = true) => link.Post(packet with { Data = [] }, latest);
    }

    [TestMethod]
    public async Task ValuesThatNeverRestHoldUpNeitherEachOtherNorAReply()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 10);
        var given = new List<string>();
        for (int version = 1; version <= 20; version++)
        {
            // All of them, one a message of the application, change again before the connection takes one more message.
            foreach (string target in (string[])["a", "b", "c"])
                Assert.IsTrue(link.Post(Reading(target, version), latest: true));
            Assert.IsTrue(link.Post(new Packet(Kind.Message, "d", Version: version), latest: true));
            if (version == 1)
                Assert.IsTrue(link.Post(new Packet(Kind.Reply, "reply")));
            given.Add((await connection.NextAsync()).Target);
            connection.Let();
        }

        Assert.IsTrue(given.IndexOf("reply") is > 0 and <= 5, string.Join(' ', given));
        foreach (string target in (string[])["a", "b", "c", "d"])
            Assert.IsTrue(given.Count(t => t == target) >= 3, string.Join(' ', given));
        connection.Let(10);
    }

    [TestMethod]
    public async Task WhatIsTakenBackIsNotSentAndMakesRoom()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 5);
        link.Post(new Packet(Kind.Message, Id: 7, Version: 1));
        Assert.AreEqual(1, (await connection.NextAsync()).Version);
        link.Post(new Packet(Kind.Message, Id: 7, Version: 2));
        link.Post(new Packet(Kind.Message, Id: 8, Version: 3));
        link.Post(new Packet(Kind.Message, Id: 7, Version: 4), latest: true);
        link.Post(new Packet(Kind.Message, Id: 8, Version: 5));
        Assert.IsFalse(link.Post(new Packet(Kind.Message, Id: 8, Version: 6)));

        link.Discard(packet => packet.Kind == Kind.Message && packet.Id == 7);
        Assert.IsTrue(link.Post(new Packet(Kind.Message, Id: 7, Version: 7), latest: true));
        Assert.IsTrue(link.Post(new Packet(Kind.Message, Id: 8, Version: 8)));
        Assert.IsFalse(link.Post(new Packet(Kind.Message, Id: 8, Version: 9)));

        connection.Let(5);
        foreach (int version in (int[])[3, 5, 7, 8])
            Assert.AreEqual(version, (await connection.NextAsync()).Version);
    }

    [TestMethod]
    public async Task AReadingNeitherOutlivesItsTargetNorComesBackAheadOfTheEnd()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 10);
        link.Post(Record(0));
        link.Post(Reading("x", 1), latest: true);
        link.Post(Reading("y", 1), latest: true);
        link.Post(new Packet(Kind.Removed, "x"));
        link.Post(Reading("x", 2), latest: true);

        connection.Let(4);
        Assert.AreEqual(Record(0), await connection.NextAsync());
        Assert.AreEqual(Reading("y", 1), await connection.NextAsync());
        Assert.AreEqual(new Packet(Kind.Removed, "x"), await connection.NextAsync());
        Assert.AreEqual(Reading("x", 2), await connection.NextAsync());
    }

    // ---- Long messages ----

    [TestMethod]
    public async Task LongMessagesArriveAsTheyWereAndAReplyPassesThem()
    {
        (IConnection here, IConnection there) = Connections.Pair();
        var arrived = new End();
        await using var receiver = new Link(there, 1, arrived.Receive, arrived.Close);
        await using var sender = new Link(here, 10, _ => default, () => { });
        const int Piece = PacketCutter.PieceBytes;
        var sent = new List<Packet>();
        // The longest there is, and the lengths from which on there is one piece more.
        foreach (int length in (int[])[here.MaxMessageBytes, Piece, Piece + 1, (2 * Piece) - 2, (2 * Piece) - 1])
        {
            Packet message = Message(sent.Count, length);
            new Random(length).NextBytes(message.Data!);
            sent.Add(message with { Kind = sent.Count % 2 == 0 ? Kind.Message : Kind.Publish });
            Assert.IsTrue(sender.Post(sent[^1]));
        }

        Assert.IsTrue(sender.Post(new Packet(Kind.Reply)));
        receiver.Start();
        sender.Start();

        Assert.AreEqual(Kind.Reply, (await arrived.NextAsync()).Kind);
        foreach (Packet expected in sent)
        {
            Packet actual = await arrived.NextAsync();
            Assert.AreEqual(expected with { Data = null }, actual with { Data = null });
            Assert.IsTrue(expected.Data.AsSpan().SequenceEqual(actual.Data));
        }
    }

    [TestMethod]
    public async Task OnceAPieceHasGoneOutAMessageGivesWayButIsNotReplaced()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 2);
        Packet value = Message(1, 40_000);
        link.Post(value with { Version = 1 }, latest: true);
        Assert.IsNull(await connection.NextPieceAsync());
        connection.Let();
        Assert.IsNull(await connection.NextPieceAsync());

        link.Post(value with { Version = 2 }, latest: true, out bool replaced);
        Assert.IsFalse(replaced);
        link.Post(value with { Version = 3 }, latest: true, out replaced);
        Assert.IsTrue(replaced);
        Assert.AreEqual(1, link.CountMessages(1), "The one that has begun does not wait.");
        Assert.IsFalse(link.Post(Message(2, 100)), "It takes up its room until the last piece.");
        link.Post(Record(1));
        link.Post(Record(2));

        connection.Let(10);
        Assert.AreEqual(Record(1), await connection.NextPieceAsync());
        Assert.AreEqual(Record(2), await connection.NextPieceAsync());
        Assert.AreEqual(1, (await connection.NextPieceAsync())?.Version);
        Assert.AreEqual(3, (await connection.NextAsync()).Version);
    }

    [TestMethod]
    public async Task ALongMessageThatIsTakenBackNeverArrives()
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 1);
        link.Post(Message(7, 60_000));
        Assert.IsNull(await connection.NextPieceAsync());
        link.Discard(packet => packet.Id == 7);
        link.Post(new Packet(Kind.Revoked, Id: 7));
        Assert.IsTrue(link.Post(Message(8, 60_000)), "There is room again.");

        connection.Let(10);
        Assert.AreEqual(Kind.Revoked, (await connection.NextPieceAsync())?.Kind);
        Assert.AreEqual(8, (await connection.NextAsync()).Id);
    }

    [TestMethod]
    [DataRow(Kind.Subscribe)]
    [DataRow(Kind.Subscribed)]
    [DataRow(Kind.Unsubscribe)]
    [DataRow(Kind.Revoked)]
    public async Task ASubscriptionBeginsAndEndsWhereItDidAmongTheMessagesOfItsChannel(object kind)
    {
        var connection = new HeldConnection();
        await using Link link = Started(connection, capacity: 10);
        Packet message = Message(0, 1000) with { Target = "t", Name = "n" };
        link.Post(message with { Id = 1 });
        link.Post(message with { Id = 2 });
        link.Post(message with { Id = 5, Name = "other" });
        link.Post(new Packet((Kind)kind, "t", "n", Id: 3));
        link.Post(Record(4));
        link.Post(message with { Id = 6 });

        connection.Let(10);
        for (int id = 1; id <= 6; id++)
            Assert.AreEqual(id, (await connection.NextAsync()).Id);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task NeitherSortOfPacketsHoldsUpTheOther(int seed)
    {
        // As many as there is room for, many short messages and many others of a piece's length. The messages were there
        // first, so all of the others go ahead of some. What the messages had before the others came does not count.
        const int Piece = PacketCutter.PieceBytes, Longest = 900_000;
        int[] ofMessages = [100, 100, 100, 3000, Piece + 1, Longest], ofOthers = [100, Piece, Piece, Piece, Piece + 1, Longest];
        var random = new Random(seed);
        var connection = new HeldConnection(maxMessageBytes: 1 << 20);
        await using var link = new Link(connection, 1000, _ => default, () => { });
        int messages = 0, others = 0, before = 0;
        while (link.Post(Message(messages, ofMessages[random.Next(ofMessages.Length)])))
            messages++;
        link.Start();

        // How many more bytes the others have had than the messages, over any time that ends now: all, and the short ones.
        // And how many bytes of messages went out since the last of the others.
        int more = 0, moreShort = 0, waited = 0;
        for (int message = 0, other = 0; message < messages; connection.Let())
        {
            Packet? packet = await connection.NextPieceAsync();
            int length = connection.Length;
            if (others == 0 && (before += length) > Longest)
            {
                while (link.Post(Message(others, ofOthers[random.Next(ofOthers.Length)]) with { Kind = Kind.Reading }))
                    others++;
            }

            if (packet?.Kind == Kind.Reading)
            {
                Assert.AreEqual(other++, packet.Id);
                more += length;
                if (length <= Piece)
                {
                    moreShort += length;
                    Assert.IsTrue(waited < 2 * Piece, $"{length} bytes waited for {waited}.");
                }

                waited = 0;
            }
            else
            {
                if (packet is not null)
                    Assert.AreEqual(message++, packet.Id);
                more = Math.Max(more - length, 0);
                moreShort = Math.Max(moreShort - length, 0);
                waited += other < others ? length : 0;
            }

            Assert.IsTrue(more < Longest + (3 * Piece), $"{more} bytes more.");
            Assert.IsTrue(moreShort < 2 * Piece, $"{moreShort} bytes of short ones more.");
            Assert.IsTrue(waited < Longest + (3 * Piece), $"The others wait for {waited} bytes.");
        }

        connection.Let(others);
    }

    [TestMethod]
    public async Task AMessageMakesUpForALongReadingButAReplyDoesNotWaitForThat()
    {
        // The message has four pieces. The reading that went ahead of the second one is as long as fifty-five.
        var connection = new HeldConnection(maxMessageBytes: 1 << 20);
        await using Link link = Started(connection, capacity: 10);
        Packet message = Message(1, 64_000), reading = Message(2, 900_000) with { Kind = Kind.Reading };
        link.Post(message);
        Assert.IsNull(await connection.NextPieceAsync());
        link.Post(reading);
        await GivenNextAsync(Kind.Reading);
        link.Post(new Packet(Kind.Reply));
        await GivenNextAsync(Kind.Reply);
        await GivenNextAsync(null);
        link.Post(new Packet(Kind.Reply));
        await GivenNextAsync(Kind.Reply);
        for (int i = 0; i < 3; i++)
            link.Post(reading);
        await GivenNextAsync(null);
        await GivenNextAsync(Kind.Message);

        // No other message waits, so that is over, also for the next one.
        await GivenNextAsync(Kind.Reading);
        await GivenNextAsync(Kind.Reading);
        await GivenNextAsync(Kind.Reading);
        link.Post(message);
        link.Post(reading);
        link.Post(reading);
        await GivenNextAsync(null);
        await GivenNextAsync(Kind.Reading);
        await GivenNextAsync(null);
        connection.Let(10);

        // What the connection is given once it has taken over the message before. Null is a piece that is not the last.
        async Task GivenNextAsync(object? kind)
        {
            connection.Let();
            Assert.AreEqual(kind, (await connection.NextPieceAsync())?.Kind);
        }
    }

    // ---- Arrivals and the end ----

    [TestMethod]
    public async Task TheNextPacketWaitsUntilTheHandlerIsDone()
    {
        var connection = new HeldConnection();
        var done = new SemaphoreSlim(0);
        var begun = Channel.CreateUnbounded<long>();
        int running = 0;
        bool together = false;
        await using var link = new Link(connection, 1, async packet =>
        {
            together |= Interlocked.Increment(ref running) > 1;
            begun.Writer.TryWrite(packet.Id);
            await done.WaitAsync();
            Interlocked.Decrement(ref running);
        }, () => { });
        link.Start();
        for (int id = 1; id <= 3; id++)
            connection.Arrive(Record(id));

        for (int id = 1; id <= 3; id++)
        {
            Assert.AreEqual(id, await begun.Reader.ReadAsync().AsTask().WaitAsync(Patience));
            Assert.IsFalse(begun.Reader.TryRead(out _));
            done.Release();
        }

        Assert.IsFalse(together);
        Assert.IsFalse(connection.Overlapped, "One send and one receive at a time.");
    }

    [TestMethod]
    public async Task ARefusalIsSentBeforeTheLinkEnds()
    {
        (IConnection here, IConnection there) = Connections.Pair();
        var other = new End();
        await using var receiver = new Link(there, 1, other.Receive, other.Close);
        receiver.Start();

        // It was never started: whoever is refused does not get that far.
        var end = new End();
        var refusing = new Link(here, 1, end.Receive, end.Close);
        Assert.IsTrue(refusing.Post(new Packet(Kind.Denied, Detail: "why")));
        refusing.Close();
        Assert.IsFalse(refusing.Post(Record(1)));

        Assert.AreEqual("why", (await other.NextAsync()).Detail);
        await other.ClosedAsync();
        await end.ClosedAsync();
    }

    [TestMethod]
    public async Task WhatArrivesAfterCloseIsNotHandedOverNorEndsTheSending()
    {
        var connection = new HeldConnection();
        var end = new End();
        var link = new Link(connection, 2, end.Receive, end.Close);
        link.Start();
        link.Post(Record(1));
        link.Post(new Packet(Kind.Denied));
        await connection.NextAsync();
        link.Close();
        connection.Arrive(Record(2));
        await UntilAsync(() => connection.Arrivals == 0);

        connection.Let(2);
        Assert.AreEqual(Kind.Denied, (await connection.NextAsync()).Kind);
        await end.ClosedAsync();
        Assert.IsFalse(end.HasMore);
    }

    [TestMethod]
    public async Task WhatTheOtherSideSaidBeforeItLeftIsHandedOver()
    {
        var connection = new HeldConnection { Broken = true };
        var end = new End();
        await using var link = new Link(connection, 1, end.Receive, end.Close);
        link.Start();
        link.Post(Record(1));
        await connection.NextAsync();
        connection.Let();
        await UntilAsync(() => !link.Post(Reading("x", 1), latest: true));

        connection.Arrive(new Packet(Kind.Denied, Detail: "why"));
        connection.Arrive(null);
        Assert.AreEqual("why", (await end.NextAsync()).Detail);
        await end.ClosedAsync();
    }

    [TestMethod]
    [DataRow("left", ConnectionEnd.Closed)]
    [DataRow("unsent", ConnectionEnd.Closed)]
    [DataRow("broken", ConnectionEnd.Broken)]
    [DataRow("damaged", ConnectionEnd.BadMessage)]
    [DataRow("joined", ConnectionEnd.BadMessage)]
    [DataRow("long", ConnectionEnd.BadMessage)]
    [DataRow("threw", ConnectionEnd.Failed)]
    [DataRow("closed", ConnectionEnd.Left)]
    public async Task ALinkEndsOnceSaysWhyAndReleasesItsConnection(string why, ConnectionEnd expected)
    {
        var connection = new HeldConnection { Broken = why is "unsent" or "broken" };
        int packets = 0, ends = 0;
        var link = new Link(
            connection, 4,
            _ => ++packets == 1 && why == "threw" ? throw new InvalidOperationException() : default,
            () => Interlocked.Increment(ref ends));
        link.Start();
        switch (why)
        {
            case "left":
                connection.Arrive(null);
                break;
            case "unsent":
                // The other side has left: the send fails first, and then the receiving end says why.
                link.Post(Record(1));
                connection.Let();
                await UntilAsync(() => !link.Post(Reading("x", 1), latest: true));
                connection.Arrive(null);
                break;
            case "broken":
                link.Post(Record(1));
                connection.Let();
                break;
            case "long":
                connection.ArriveBytes(new byte[connection.MaxMessageBytes + 1]);
                connection.Arrive(Record(1));
                break;
            case "damaged":
                // Empty, which is not the same as the end of the connection.
                connection.ArriveBytes([]);
                connection.Arrive(Record(1));
                break;
            case "joined":
                // One of the link's own packets does not come in pieces.
                byte[] record = PacketFormat.Write(Record(1));
                connection.ArriveBytes([PacketCutter.First, .. record.AsSpan(0, 9)]);
                connection.ArriveBytes([PacketCutter.Last, .. record.AsSpan(9)]);
                connection.Arrive(Record(2));
                break;
            case "threw":
                connection.Arrive(Record(1));
                connection.Arrive(Record(2));
                break;
            default:
                Parallel.For(0, 8, _ => link.Close());
                break;
        }

        await UntilAsync(() => Volatile.Read(ref ends) > 0);
        Parallel.For(0, 8, _ => link.Close());
        await link.DisposeAsync().AsTask().WaitAsync(Patience);
        Assert.AreEqual(1, ends);
        Assert.AreEqual(1, connection.Disposals);
        Assert.AreEqual(why == "threw" ? 1 : 0, packets);
        Assert.AreEqual(expected, link.End);
        Assert.AreEqual(expected is not (ConnectionEnd.Closed or ConnectionEnd.Left), link.Fault is not null);
        Assert.IsFalse(link.Post(Record(3)));
    }

    [TestMethod]
    public async Task NothingTheLinkCallsRunsInsideACall()
    {
        // The callbacks and the connection need the lock under which the owner calls the link. On its thread they would get it.
        var owner = new Lock();
        int calls = 0;
        void Count()
        {
            lock (owner)
                calls++;
        }

        void Call(Action call)
        {
            lock (owner)
            {
                int before = calls;
                call();
                Assert.AreEqual(before, calls);
            }
        }

        Task CalledAsync(int times) => UntilAsync(() => Volatile.Read(ref calls) == times);

        var connection = new HeldConnection { Entered = Count };
        connection.Let();
        connection.Arrive(Record(1));
        var link = new Link(connection, 4, _ => { Count(); return default; }, Count);
        Call(link.Start);
        await CalledAsync(3); // Received, handed over, and waiting for the next one.
        Call(() => link.Post(Record(2)));
        await CalledAsync(4);
        Call(link.Close);
        await CalledAsync(6); // Disposed of, and the owner told.
        await link.DisposeAsync().AsTask().WaitAsync(Patience);
    }

    [TestMethod]
    public Task AConnectionThatIsStuckDoesNotKeepTheLinkFromEnding() =>
        Task.WhenAll(CloseStuckLinkAsync(broken: false), CloseStuckLinkAsync(broken: true));

    private static async Task CloseStuckLinkAsync(bool broken)
    {
        // Broken, it fails to send and never says that the other side has left. Otherwise it does not even fail.
        var connection = new HeldConnection { Stuck = true, Broken = broken };
        var end = new End();
        var link = new Link(connection, 2, end.Receive, end.Close);
        link.Start();
        link.Post(Record(1));
        await connection.NextAsync();
        if (broken)
            connection.Let();
        else
            link.Close();
        await end.ClosedAsync();
        Assert.AreEqual(1, connection.Disposals, broken ? "After a failed send" : "After an explicit close");
    }

    private static Packet Record(long id) => new(Kind.Record, Id: id);

    private static Packet Reading(string target, long version) => new(Kind.Reading, target, Version: version);

    // Without names, a message on the connection is as long as its data and a fixed number of bytes.
    private static Packet Message(long id, int bytes) =>
        new(Kind.Message, Id: id, Data: new byte[bytes - PacketFormat.Write(new Packet(Kind.Message, Data: [])).Length]);

    private static Link Started(IConnection connection, int capacity)
    {
        var link = new Link(connection, capacity, _ => default, () => { });
        link.Start();
        return link;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var patience = new CancellationTokenSource(Patience);
        while (!condition())
            await Task.Delay(1, patience.Token);
    }

    /// <summary>What a link told its owner.</summary>
    private sealed class End
    {
        private readonly Channel<Packet> _packets = Channel.CreateUnbounded<Packet>();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasMore => _packets.Reader.TryPeek(out _);

        public ValueTask Receive(Packet packet) => _packets.Writer.WriteAsync(packet);

        public void Close() => _closed.SetResult();

        public Task<Packet> NextAsync() => _packets.Reader.ReadAsync().AsTask().WaitAsync(Patience);

        public Task ClosedAsync() => _closed.Task.WaitAsync(Patience);
    }

    /// <summary>Is given one message at a time, and takes it over when the test lets it.</summary>
    private sealed class HeldConnection(int maxMessageBytes = 1 << 16) : IConnection
    {
        private readonly Channel<byte[]> _given = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]?> _arriving = Channel.CreateUnbounded<byte[]?>();
        private readonly PacketJoiner _joiner = new(maxMessageBytes);
        private readonly SemaphoreSlim _room = new(0);
        private int _sends;
        private int _receives;
        private int _disposals;

        public int MaxMessageBytes => maxMessageBytes;

        public int Disposals => _disposals;

        /// <summary>Two sends or two receives were under way together.</summary>
        public bool Overlapped { get; private set; }

        /// <summary>The messages the link has not received yet.</summary>
        public int Arrivals => _arriving.Reader.Count;

        /// <summary>A send fails once the test lets it.</summary>
        public bool Broken { get; init; }

        /// <summary>What is under way does not even end when it is cancelled.</summary>
        public bool Stuck { get; init; }

        /// <summary>Told of every call the link makes.</summary>
        public Action? Entered { get; init; }

        /// <summary>The bytes of the message that was read last.</summary>
        public int Length { get; private set; }

        /// <summary>The next packet the link gave the connection, taken over or not, whole or in pieces.</summary>
        public async Task<Packet> NextAsync()
        {
            while (true)
            {
                if (await NextPieceAsync() is { } packet)
                    return packet;
            }
        }

        /// <summary>What the next message the link gave the connection completes. Null for a piece before the last one.</summary>
        public async Task<Packet?> NextPieceAsync()
        {
            byte[] message = await _given.Reader.ReadAsync().AsTask().WaitAsync(Patience);
            Length = message.Length;
            return PacketJoiner.IsPiece(message) ? _joiner.Add(message) : PacketFormat.Read(message);
        }

        public void Let(int messages = 1) => _room.Release(messages);

        public void Arrive(Packet? packet) => ArriveBytes(packet is null ? null : PacketFormat.Write(packet));

        public void ArriveBytes(byte[]? message) => _arriving.Writer.TryWrite(message);

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            Entered?.Invoke();
            Overlapped |= Interlocked.Increment(ref _sends) > 1;
            _given.Writer.TryWrite(message.ToArray());
            await _room.WaitAsync(Stuck ? CancellationToken.None : cancellationToken);
            Interlocked.Decrement(ref _sends);
            if (Broken)
                throw new IOException("The connection broke.");
        }

        public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            Entered?.Invoke();
            Overlapped |= Interlocked.Increment(ref _receives) > 1;
            byte[]? message = await _arriving.Reader.ReadAsync(Stuck ? CancellationToken.None : cancellationToken);
            Interlocked.Decrement(ref _receives);
            return message is null ? default(ReadOnlyMemory<byte>?) : new ReadOnlyMemory<byte>(message);
        }

        public ValueTask DisposeAsync()
        {
            Entered?.Invoke();
            Interlocked.Increment(ref _disposals);
            if (!Stuck)
                _arriving.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
