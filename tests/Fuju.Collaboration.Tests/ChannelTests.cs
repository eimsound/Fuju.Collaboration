using System.Collections.Concurrent;

namespace Fuju.Collaboration.Tests;

[TestClass]
public sealed class ChannelTests
{
    private static readonly SharedChannel<int> Ordered = new("numbers", Codecs.Int32, capacity: 3);
    private static readonly SharedChannel<int> Latest = new("meter", Codecs.Int32, Delivery.Latest);

    [TestMethod]
    public async Task ASubscriberWhoCannotKeepUpHoldsUpNobodyAndLearnsIt()
    {
        await using var host = new Host("test");
        await using var alice = await JoinAsync(host, "alice");
        var slow = new HeldConnection();
        await using var bob = await JoinAsync(host, "bob", slow);
        await using var output = host.Open(Ordered, "x", canSubscribe: _ => true);
        var (atAlice, atBob) = (new ConcurrentQueue<int>(), new ConcurrentQueue<int>());
        await using var first = await alice.SubscribeAsync(Ordered, "x", atAlice.Enqueue);
        var second = await bob.SubscribeAsync(Ordered, "x", atBob.Enqueue);

        // Bob's connection takes the first message, three more wait for it, and for the fifth there is no room.
        slow.Hold();
        output.Publish(1);
        await slow.Taken;
        for (int number = 2; number <= 10; number++)
        {
            output.Publish(number);
            await Until(() => atAlice.Count == number);
            Assert.AreEqual(number < 5 ? (number - 1, 0L) : (0, 4L), output.Backlog("bob"));
        }
        Assert.IsTrue(atAlice.SequenceEqual(Enumerable.Range(1, 10)));
        CollectionAssert.AreEqual(new[] { "alice" }, output.Subscribers.ToArray());

        // What the connection had taken already still arrives. After it comes the end, not a message with a gap before it.
        slow.Release();
        await Until(() => second.End == ChannelEnd.Behind);
        CollectionAssert.AreEqual(new[] { 1 }, atBob.ToArray());

        await using var again = await bob.SubscribeAsync(Ordered, "x", atBob.Enqueue);
        output.Publish(11);
        await Until(() => atBob.LastOrDefault() == 11);
        Assert.IsTrue(again.IsActive && first.IsActive);
    }

    [TestMethod]
    public async Task OnlyTheNewestUnsentMessageOfEachSourceIsKept()
    {
        await using var host = new Host("test");
        var slow = new HeldConnection();
        await using var bob = await JoinAsync(host, "bob", slow);
        await using var output = host.Open(Latest, "x", canSubscribe: _ => true);
        var received = new ConcurrentQueue<string>();
        await using var subscription = await bob.SubscribeAsync(Latest, "x", (source, value) => received.Enqueue(source + value));

        slow.Hold();
        output.Publish(0);
        await slow.Taken;
        for (int value = 1; value <= 500; value++)
        {
            output.Publish(value, "ann");
            output.Publish(-value, "eve");
        }
        await Until(() => output.Backlog("bob") == (2, 998));
        slow.Release();
        await Until(() => received.Count == 3);
        CollectionAssert.AreEqual(new[] { "0", "ann500", "eve-500" }, received.ToArray());
        Assert.AreEqual((0, 998L), output.Backlog("bob"));
    }

    [TestMethod]
    public async Task WhatWaitsForABusyHostIsLimitedAndCountedToo()
    {
        using ManualResetEventSlim busy = new(), free = new();
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        await using var work = host.Open(Ordered, "work", canSubscribe: _ => false, canPublish: _ => true, received: (_, _) =>
        {
            busy.Set();
            free.Wait(Patience);
        });
        await using var numbers = host.Open(Ordered, "x", canSubscribe: _ => true);
        await using var meter = host.Open(Latest, "x", canSubscribe: _ => true);
        var received = new ConcurrentQueue<string>();
        var first = await bob.SubscribeAsync(Ordered, "x", number => received.Enqueue($"{number}"));
        await using var second = await bob.SubscribeAsync(Latest, "x", (source, value) => received.Enqueue(source + value));

        // Nothing can be sent while the application is at work in the host's turn, and other threads go on publishing.
        Assert.IsTrue(bob.Publish(Ordered, "work", 0) && busy.Wait(Patience));
        for (int number = 1; number <= 3; number++) numbers.Publish(number);
        Assert.AreEqual((3, 0L), numbers.Backlog("bob"));
        numbers.Publish(4);
        Assert.AreEqual((0, 4L), numbers.Backlog("bob"));
        await Until(() => first.End == ChannelEnd.Behind);
        for (int value = 1; value <= 500; value++)
        {
            meter.Publish(value, "ann");
            meter.Publish(-value, "eve");
        }
        Assert.AreEqual((2, 998L), meter.Backlog("bob"));

        free.Set();
        await Until(() => received.Count == 2);
        CollectionAssert.AreEqual(new[] { "ann500", "eve-500" }, received.ToArray());
    }

    [TestMethod]
    public async Task WhatWasPublishedBeforeASubscriptionBeganIsNotForIt()
    {
        using ManualResetEventSlim asked = new(), answer = new();
        bool hesitates = false;
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        await using var output = host.Open(Ordered, "x", canSubscribe: _ =>
        {
            if (!Volatile.Read(ref hesitates)) return true;
            asked.Set();
            return answer.Wait(Patience);
        });
        var received = new ConcurrentQueue<int>();
        var old = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);

        // While the host is asked about the next subscription, too many messages end the old one. Their turn to be sent comes
        // when the next has begun.
        Volatile.Write(ref hesitates, true);
        var subscribing = bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        Assert.IsTrue(asked.Wait(Patience));
        for (int number = 1; number <= 4; number++) output.Publish(number);
        answer.Set();
        await using var fresh = await subscribing;
        output.Publish(5);
        await Until(() => received.Contains(5));
        CollectionAssert.AreEqual(new[] { 5 }, received.ToArray());
        Assert.AreEqual(ChannelEnd.Behind, old.End);
    }

    [TestMethod]
    public async Task ASecondSubscriptionToATargetIsRefusedAndTheFirstGoesOn()
    {
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        await using var x = host.Open(Ordered, "x", canSubscribe: _ => true);
        await using var y = host.Open(Ordered, "y", canSubscribe: _ => true);
        x.Subscribed += who => x.SendTo(who, 1);
        var received = new ConcurrentQueue<int>();
        var first = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(() => bob.SubscribeAsync(Ordered, "x", received.Enqueue));
        Assert.AreEqual(ChannelEnd.Duplicate, refused.Reason);
        await using var elsewhere = await bob.SubscribeAsync(Ordered, "y", received.Enqueue);
        x.Publish(2);
        await Until(() => received.Contains(2));
        CollectionAssert.AreEqual(new[] { 1, 2 }, received.ToArray());

        await first.DisposeAsync();
        await using var next = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        await Until(() => received.Count == 3);
        CollectionAssert.AreEqual(new[] { 1, 2, 1 }, received.ToArray());
    }

    [TestMethod]
    public async Task BothSidesHaveToDeclareAChannelAlike()
    {
        // Otherwise a subscriber would take what Latest leaves for everything, or wait for messages that go another way.
        var link = new DirectLink();
        SharedChannel<byte[]>[] declarations =
        [
            new("frames", Codecs.Bytes), new("frames", Codecs.Bytes, Delivery.Latest), new("frames", new OtherBytes()),
            new("frames", Codecs.Bytes, link: link), new("frames", Codecs.Bytes, Delivery.Latest, link: link),
        ];
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        var answers = new ConcurrentQueue<string>();
        bob.PublishDenied += (_, _) => answers.Enqueue("denied");
        foreach (var ours in declarations)
        {
            await using var output = host.Open(ours, "x", canSubscribe: _ => true, canPublish: _ => true, received: (_, _) => answers.Enqueue("taken"));
            foreach (var theirs in declarations)
            {
                var end = ChannelEnd.None;
                try
                {
                    await using var subscription = await bob.SubscribeAsync(theirs, "x", _ => { });
                }
                catch (ChannelException refused)
                {
                    end = refused.Reason;
                }
                Assert.AreEqual(theirs == ours ? ChannelEnd.None : ChannelEnd.Format, end);
                Assert.IsTrue(bob.Publish(theirs, "x", [1]));
                await Until(() => !answers.IsEmpty);
                Assert.IsTrue(answers.TryDequeue(out string? answer));
                Assert.AreEqual(theirs == ours ? "taken" : "denied", answer);
            }
        }
    }

    [TestMethod]
    public async Task PermittingAgainDoesNotResumeASubscription()
    {
        bool permitted = true;
        await using var host = new Host("test");
        var slow = new HeldConnection();
        await using var bob = await JoinAsync(host, "bob", slow);
        await using var output = host.Open(Ordered, "x", canSubscribe: _ => Volatile.Read(ref permitted));
        var received = new ConcurrentQueue<int>();
        var old = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        var ended = new TaskCompletionSource();
        old.Ended += ended.SetResult;

        // 1 has left the host and 2 waits there when the permission goes and comes back.
        slow.Hold();
        output.Publish(1);
        await slow.Taken;
        output.Publish(2);
        Volatile.Write(ref permitted, false);
        output.Refresh();
        await Until(() => output.Subscribers.Count == 0);
        Volatile.Write(ref permitted, true);
        output.Publish(3);
        slow.Release();
        await ended.Task.WaitAsync(Patience);
        Assert.AreEqual(ChannelEnd.Denied, old.End);

        await using var fresh = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        Assert.AreNotEqual(old.Number, fresh.Number);
        output.Publish(4);
        await Until(() => received.Contains(4));
        CollectionAssert.AreEqual(new[] { 1, 4 }, received.ToArray());

        // Without a refresh the next message notices.
        Volatile.Write(ref permitted, false);
        output.Publish(5);
        await Until(() => fresh.End == ChannelEnd.Denied);
        Assert.IsFalse(received.Contains(5));
        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(() => bob.SubscribeAsync(Ordered, "x", received.Enqueue));
        Assert.AreEqual(ChannelEnd.Denied, refused.Reason);
    }

    [TestMethod]
    public async Task AMessageReachesOnlyTheParticipantAndTheTargetItIsFor()
    {
        await using var host = new Host("test");
        await using var alice = await JoinAsync(host, "alice");
        await using var bob = await JoinAsync(host, "bob");
        await using var x = host.Open(Ordered, "x", canSubscribe: _ => true);
        await using var y = host.Open(Ordered, "y", canSubscribe: _ => true);
        var received = new ConcurrentQueue<string>();
        await using var one = await alice.SubscribeAsync(Ordered, "x", n => received.Enqueue($"alice x {n}"));
        await using var two = await bob.SubscribeAsync(Ordered, "x", n => received.Enqueue($"bob x {n}"));
        await using var three = await bob.SubscribeAsync(Ordered, "y", n => received.Enqueue($"bob y {n}"));

        x.Publish(1);
        x.SendTo("bob", 2);
        y.SendTo("alice", 3);
        y.Publish(4);
        x.Publish(5);
        await Until(() => received.Count == 6);
        CollectionAssert.AreEqual(new[] { "alice x 1", "alice x 5" }, received.Where(r => r.StartsWith("alice")).ToArray());
        CollectionAssert.AreEqual(new[] { "bob x 1", "bob x 2", "bob x 5" }, received.Where(r => r.StartsWith("bob x")).ToArray());
        CollectionAssert.AreEqual(new[] { "bob y 4" }, received.Where(r => r.StartsWith("bob y")).ToArray());
    }

    [TestMethod]
    public async Task TheHostTakesMessagesOnlyFromThoseWhoMayPublishNow()
    {
        string speaker = "alice";
        await using var host = new Host("test");
        await using var alice = await JoinAsync(host, "alice");
        await using var bob = await JoinAsync(host, "bob");
        var received = new ConcurrentQueue<string>();
        await using var input = host.Open(Ordered, "x", canSubscribe: _ => false,
            canPublish: who => who == Volatile.Read(ref speaker), received: (who, n) => received.Enqueue(who + n));
        await using var closed = host.Open(Ordered, "listeners only", canSubscribe: _ => true);
        var denied = new ConcurrentQueue<string>();
        alice.PublishDenied += (channel, target) => denied.Enqueue($"alice {channel} {target}");
        bob.PublishDenied += (channel, target) => denied.Enqueue($"bob {channel} {target}");

        // Every refused message has an answer of its own, and what is refused before does not come through later.
        Assert.IsTrue(bob.Publish(Ordered, "x", 1) && bob.Publish(Ordered, "x", 2));
        await Until(() => denied.Count == 2);
        Assert.IsTrue(alice.Publish(Ordered, "x", 3) && alice.Publish(Ordered, "x", 4));
        await Until(() => received.Count == 2);
        Volatile.Write(ref speaker, "bob");
        Assert.IsTrue(alice.Publish(Ordered, "x", 5) && bob.Publish(Ordered, "x", 6));
        await Until(() => received.Count == 3 && denied.Count == 3);
        Assert.IsTrue(alice.Publish(Ordered, "listeners only", 7) && alice.Publish(Ordered, "nowhere", 8));
        await Until(() => denied.Count == 5);

        CollectionAssert.AreEqual(new[] { "alice3", "alice4", "bob6" }, received.ToArray());
        CollectionAssert.AreEqual(new[] { "bob numbers x", "bob numbers x", "alice numbers x", "alice numbers listeners only",
            "alice numbers nowhere" }, denied.ToArray());
    }

    [TestMethod]
    public async Task AnOwnLinkCarriesOneSubscriptionAndStopsWithIt()
    {
        bool permitted = true;
        var link = new DirectLink();
        var frames = new SharedChannel<byte[]>("frames", Codecs.Bytes, link: link);
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        await using var output = host.Open(frames, "x", canSubscribe: _ => Volatile.Read(ref permitted));
        var received = new ConcurrentQueue<byte>();
        var old = await bob.SubscribeAsync(frames, "x", frame => received.Enqueue(frame[0]));
        output.Publish([1]);
        var oldEnd = link.Ends.Single();
        Assert.AreEqual((old.Number, "bob", "frames", "x"),
            (oldEnd.Binding.Number, oldEnd.Binding.Participant, oldEnd.Binding.Channel, oldEnd.Binding.Target));

        // The two ends are told, and what the link still delivers or reports for the old subscription does nothing.
        var ended = new TaskCompletionSource();
        old.Ended += ended.SetResult;
        Volatile.Write(ref permitted, false);
        output.Refresh();
        await ended.Task.WaitAsync(Patience);
        await oldEnd.SenderStopped.Task.WaitAsync(Patience);
        await oldEnd.ReceiverStopped.Task.WaitAsync(Patience);
        output.Publish([2]);
        oldEnd.Received(new byte[] { 3 });

        Volatile.Write(ref permitted, true);
        var fresh = await bob.SubscribeAsync(frames, "x", frame => received.Enqueue(frame[0]));
        oldEnd.Received(new byte[] { 4 });
        oldEnd.SenderClosed();
        oldEnd.ReceiverClosed();
        output.Publish([5]);
        Assert.IsTrue(fresh.IsActive && fresh.Number != old.Number);
        CollectionAssert.AreEqual(new byte[] { 1, 5 }, received.ToArray());

        // The end of the connection ends it as well, at both ends.
        await bob.DisposeAsync();
        Assert.AreEqual(ChannelEnd.Disconnected, fresh.End);
        await link.Ends.Last().SenderStopped.Task.WaitAsync(Patience);
        await link.Ends.Last().ReceiverStopped.Task.WaitAsync(Patience);
    }

    [TestMethod]
    public async Task ClosingAChannelWaitsForALinkThatIsStillOpening()
    {
        using ManualResetEventSlim opening = new(), proceed = new();
        var link = new DirectLink
        {
            Opening = () =>
            {
                opening.Set();
                proceed.Wait(Patience);
            },
        };
        var frames = new SharedChannel<byte[]>("frames", Codecs.Bytes, link: link);
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        var output = host.Open(frames, "x", canSubscribe: _ => true);
        var subscribing = bob.SubscribeAsync(frames, "x", _ => { });
        Assert.IsTrue(opening.Wait(Patience));

        var closed = output.DisposeAsync().AsTask();
        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(() => subscribing);
        Assert.AreEqual(ChannelEnd.Closed, refused.Reason);
        Assert.IsFalse(closed.IsCompleted, "The link is still being opened.");
        proceed.Set();
        await closed.WaitAsync(Patience);
        Assert.IsTrue(link.Ends.Single().SenderStopped.Task.IsCompleted);
    }

    [TestMethod]
    public async Task ASubscriptionMayEndInsideItsOwnMessageWhileAnotherThreadEndsIt()
    {
        // The link hands a message over inside the host's send, so both ends are in use when the application ends them.
        var link = new DirectLink();
        var frames = new SharedChannel<byte[]>("frames", Codecs.Bytes, link: link);
        await using var host = new Host("test");
        await using var bob = await JoinAsync(host, "bob");
        var output = host.Open(frames, "x", canSubscribe: _ => true);
        ChannelSubscription? subscription = null;
        Task? left = null, closed = null;
        bool ended = false, undisturbed = false;
        int handled = 0;
        subscription = await bob.SubscribeAsync(frames, "x", _ =>
        {
            handled++;
            closed = Task.Run(() => output.DisposeAsync().AsTask());
            bool closing = SpinWait.SpinUntil(() => output.Subscribers.Count == 0, Patience);
            subscription!.Ended += () => ended = true;
            left = subscription.DisposeAsync().AsTask();
            undisturbed = closing && !SpinWait.SpinUntil(() => ended || left.IsCompleted || closed.IsCompleted
                || link.Ends.Single().SenderStopped.Task.IsCompleted, TimeSpan.FromMilliseconds(100));
        });
        await Task.Run(() => output.Publish([1])).WaitAsync(Patience);
        Assert.IsTrue(undisturbed, "An end was stopped, or announced, under the message that was being handled.");
        await left!.WaitAsync(Patience);
        await closed!.WaitAsync(Patience);
        link.Ends.Single().Received(new byte[] { 2 });
        await Until(() => ended);
        Assert.AreEqual(1, handled);
    }

    [TestMethod]
    public async Task AfterAReconnectionTheApplicationSubscribesAgain()
    {
        await using var host = new Host("test");
        var (hostEnd, sessionEnd) = Connections.Pair();
        var accepting = host.AcceptAsync(hostEnd, "bob");
        await using var bob = await Session.JoinAsync(sessionEnd, "test");
        await accepting;
        await using var output = host.Open(Ordered, "x", canSubscribe: _ => true);
        var left = new ConcurrentQueue<string>();
        output.Unsubscribed += left.Enqueue;
        var received = new ConcurrentQueue<int>();
        var old = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);

        await hostEnd.DisposeAsync();
        await Until(() => old.End == ChannelEnd.Disconnected && left.Count == 1);
        Assert.IsFalse(bob.Publish(Ordered, "x", 0));
        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(() => bob.SubscribeAsync(Ordered, "x", received.Enqueue));
        Assert.AreEqual(ChannelEnd.Disconnected, refused.Reason);

        (hostEnd, sessionEnd) = Connections.Pair();
        accepting = host.AcceptAsync(hostEnd, "bob");
        await bob.ReconnectAsync(sessionEnd);
        await accepting;
        output.Publish(1);
        await using var fresh = await bob.SubscribeAsync(Ordered, "x", received.Enqueue);
        output.Publish(2);
        await Until(() => !received.IsEmpty);
        CollectionAssert.AreEqual(new[] { 2 }, received.ToArray());
        Assert.IsTrue(fresh.Number > old.Number);
    }

    [TestMethod]
    public async Task AFailureInTheApplicationIsReportedAndEndsOnlyWhatItConcerns()
    {
        await using var host = new Host("test");
        var faults = new ConcurrentQueue<string>();
        host.Faulted += fault => faults.Enqueue(fault.Message);
        await using var alice = await JoinAsync(host, "alice");
        await using var bob = await JoinAsync(host, "bob");
        var link = new DirectLink { Fails = "bob" };
        var frames = new SharedChannel<byte[]>("frames", Codecs.Bytes, link: link);
        await using var output = host.Open(frames, "x", canSubscribe: _ => true);
        output.Unsubscribed += who => throw new InvalidOperationException($"told of {who}");
        var received = new ConcurrentQueue<byte>();
        await using var one = await bob.SubscribeAsync(frames, "x", _ => { });
        await using var two = await alice.SubscribeAsync(frames, "x", frame => received.Enqueue(frame[0]));

        output.Publish([1]);
        output.Publish([2]);
        await Until(() => faults.Count == 2 && one.End == ChannelEnd.Link);
        CollectionAssert.AreEquivalent(new[] { "bob's link failed", "told of bob" }, faults.ToArray());
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, received.ToArray());
        Assert.IsTrue(two.IsActive);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static async Task Until(Func<bool> condition)
    {
        long start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > Patience.TotalMilliseconds) Assert.Fail("It did not happen in time.");
            await Task.Delay(1);
        }
    }

    private static async Task<Session> JoinAsync(Host host, string participant, HeldConnection? held = null)
    {
        var (hostEnd, sessionEnd) = Connections.Pair();
        if (held is not null) (held.Inner, hostEnd) = (hostEnd, held);
        var accepting = host.AcceptAsync(hostEnd, participant);
        var session = await Session.JoinAsync(sessionEnd, "test");
        await accepting;
        return session;
    }

    // The host's end of a connection that takes one message and then no more until it is released.
    private sealed class HeldConnection : IConnection
    {
        private volatile TaskCompletionSource _open = Completed();
        private volatile TaskCompletionSource _taken = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IConnection Inner { get; set; } = null!;
        public int MaxMessageBytes => Inner.MaxMessageBytes;

        // A message has been taken since the last hold, and has not arrived.
        public Task Taken => _taken.Task.WaitAsync(Patience);

        public void Hold() => _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _open.TrySetResult();

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            if (!_open.Task.IsCompleted) _taken.TrySetResult();
            await _open.Task.WaitAsync(cancellationToken);
            await Inner.SendAsync(message, cancellationToken);
        }

        public ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            Inner.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => Inner.DisposeAsync();

        private static TaskCompletionSource Completed()
        {
            var completed = new TaskCompletionSource();
            completed.SetResult();
            return completed;
        }
    }

    // A link that hands each message to the other end inside the call that sends it.
    private sealed class DirectLink : IChannelLink
    {
        public ConcurrentQueue<Ends> Ends { get; } = [];
        public string? Fails { get; init; }
        public Action? Opening { get; init; }
        public bool IsReliable => true;
        public int MaxMessageBytes => 100;

        public IChannelSender OpenSender(ChannelBinding binding, Action closed)
        {
            Opening?.Invoke();
            var ends = new Ends(binding, closed, binding.Participant == Fails);
            Ends.Enqueue(ends);
            return ends;
        }

        // The offer tells which sending end this one belongs to.
        public IAsyncDisposable OpenReceiver(ChannelBinding binding, ReadOnlyMemory<byte> offer,
            Action<ReadOnlyMemory<byte>> received, Action closed)
        {
            var ends = Ends.Single(ends => offer.Span.SequenceEqual(ends.Offer.Span));
            (ends.Received, ends.ReceiverClosed) = (received, closed);
            return new Receiver(ends);
        }

        private sealed class Receiver(Ends ends) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                ends.ReceiverStopped.SetResult();
                return default;
            }
        }
    }

    private sealed class OtherBytes : ICodec<byte[]>
    {
        public string Format => "other bytes";
        public byte[] Encode(byte[] value) => value;
        public byte[] Decode(ReadOnlySpan<byte> data) => data.ToArray();
    }

    private sealed class Ends(ChannelBinding binding, Action senderClosed, bool fails) : IChannelSender
    {
        public ChannelBinding Binding => binding;
        public Action SenderClosed => senderClosed;
        public Action<ReadOnlyMemory<byte>> Received { get; set; } = null!;
        public Action ReceiverClosed { get; set; } = null!;
        public TaskCompletionSource SenderStopped { get; } = new();
        public TaskCompletionSource ReceiverStopped { get; } = new();
        public ReadOnlyMemory<byte> Offer { get; } = Guid.NewGuid().ToByteArray();

        public bool Send(ReadOnlyMemory<byte> message)
        {
            if (fails) throw new IOException($"{binding.Participant}'s link failed");
            Received(message);
            return true;
        }

        // Fails when it is stopped twice.
        public ValueTask DisposeAsync()
        {
            SenderStopped.SetResult();
            return default;
        }
    }
}
