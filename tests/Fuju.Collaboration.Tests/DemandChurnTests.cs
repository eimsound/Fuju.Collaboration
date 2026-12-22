using System.Runtime.CompilerServices;
using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// Targets that come and go while the host cannot hear of it. The test is the host, so that it says what a real one says too
/// late, exactly when it is too late.
/// </summary>
[TestClass]
public sealed class DemandChurnTests
{
    // A scrolls through a long list while the return is under way: a row is watched when it comes into view and given up when
    // it leaves. With the connection slow enough that goes on for as long as A likes.
    [TestMethod]
    public async Task WhatComesAndGoesUnheardLeavesNothing()
    {
        (Session session, IConnection host) = await JoinAsync();
        await using Session leaving = session;
        Reading<int> first = session.Watch("first", Codecs.Int32), second = session.Watch("second", Codecs.Int32);
        long one = (await ReadAsync(host, Kind.Watch, "first")).Id, two = (await ReadAsync(host, Kind.Watch, "second")).Id;

        (Task returning, host, _) = await EnterAsync(session.ReconnectAsync);
        WeakReference[] rows = [.. Enumerable.Range(0, 100).Select(row => WatchAndLeave(session, row))];
        GC.Collect();
        Assert.IsFalse(rows.Any(row => row.IsAlive), "The names of targets that nobody watches are kept.");

        // The rest in the order in which it came about, so that the host never has more to follow than A watched at a time.
        first.Dispose();
        using Reading<int> opened = session.Watch("opened", Codecs.Int32);
        second.Dispose();
        using Reading<int> again = session.Watch("first", Codecs.Int32);
        await SendAsync(host, new Packet(Kind.Ready));
        await Soon(returning);
        session.Send("opened", Add, Codecs.Int32, 1);
        Assert.AreEqual(one, (await ReadAsync(host, Kind.Unwatch, "first")).Id);
        await ReadAsync(host, Kind.Watch, "opened");
        Assert.AreEqual(two, (await ReadAsync(host, Kind.Unwatch, "second")).Id);
        Assert.IsGreaterThan(two, (await ReadAsync(host, Kind.Watch, "first")).Id);
        await ReadAsync(host, Kind.Invoke, "opened");
    }

    // A closes two windows and opens one of them again. The host takes both for open, since it was told so with the request to
    // return, and what it says of them is still on its way.
    [TestMethod]
    public async Task WhatIsSaidOfAClosedWindowComesTooLate()
    {
        (Session session, IConnection host) = await JoinAsync();
        await using Session leaving = session;
        Reading<int> closed = session.Watch("closed", Codecs.Int32), reopened = session.Watch("reopened", Codecs.Int32);
        using Reading<int> open = session.Watch("open", Codecs.Int32);
        Request toClosed = session.Send("closed", Add, Codecs.Int32, 1), toReopened = session.Send("reopened", Add, Codecs.Int32, 1),
            toOpen = session.Send("open", Add, Codecs.Int32, 1);
        var recorded = new Log<(string Target, long Number, long Version)>();
        session.Recorded += record =>
            recorded.Add((record.Invocation.Target, record.Invocation.Number, record.Invocation.Version));

        (Task returning, host, Dictionary<string, long> watched) = await EnterAsync(session.ReconnectAsync);
        foreach (string target in new[] { "closed", "reopened", "open" })
            await SendAsync(host, PressOfB(1, target, watched[target]));
        await SendAsync(host, new Packet(Kind.Ready));

        // The question about the first press shows that the records have arrived.
        Assert.AreEqual(toClosed.Number, (await ReadAsync(host, Kind.Inspect)).Id);
        closed.Dispose();
        reopened.Dispose();
        using Reading<int> again = session.Watch("reopened", Codecs.Int32);
        await SendAsync(host, new Packet(Kind.Reply, Id: toClosed.Number, Version: 7, Outcome: Outcome.Applied));
        Assert.AreEqual(toReopened.Number, (await ReadAsync(host, Kind.Inspect)).Id);
        await SendAsync(host, new Packet(Kind.Reply, Id: toReopened.Number, Version: 8, Outcome: Outcome.Applied));
        Assert.AreEqual(toOpen.Number, (await ReadAsync(host, Kind.Inspect)).Id);
        await SendAsync(host, new Packet(Kind.Reply, Id: toOpen.Number, Version: 9, Outcome: Outcome.Applied));
        await Soon(returning);

        // The reading of the first two was for the windows that were closed. The one that is open now may never get any: the
        // host may have withdrawn the target before it hears of that window.
        foreach (Request request in new[] { toClosed, toReopened })
        {
            Receipt late = await Soon(request.Completion);
            Assert.AreEqual((Outcome.Applied, null), (late.Outcome, late.RequiredVersion), $"A waits for '{late.Target}' in vain.");
        }

        Assert.AreEqual(9, (await Soon(toOpen.Completion)).RequiredVersion);

        // Now the host hears of it. One more press from before is still on its way, and one that came after follows it.
        await ReadAsync(host, Kind.Unwatch, "closed");
        await ReadAsync(host, Kind.Unwatch, "reopened");
        long number = (await ReadAsync(host, Kind.Watch, "reopened")).Id;
        await SendAsync(host, PressOfB(2, "reopened", watched["reopened"]));
        await SendAsync(host, PressOfB(3, "reopened", number));

        // An answer that follows them shows that they have arrived. The number of the subscription is not for the application.
        Request last = session.Send("open", Add, Codecs.Int32, 1);
        await SendAsync(host, new Packet(Kind.Reply, Id: last.Number, Outcome: Outcome.Applied));
        await Soon(last.Completion);
        CollectionAssert.AreEqual(new[] { ("open", 1L, 0L), ("reopened", 3L, 0L) }, recorded.Items);
    }

    // What a host lets a participant know of a press, who watches the target under this number.
    private static Packet PressOfB(long press, string target, long watch) =>
        new(Kind.Record, target, Add, "B", Id: press, Version: watch, Outcome: Outcome.Applied);

    // On its own, so that nothing of the row is left on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference WatchAndLeave(Session session, int row)
    {
        string target = $"row/{row}";
        session.Watch(target, Codecs.Int32).Dispose();
        return new WeakReference(target);
    }

    private static async Task<(Session Session, IConnection Host)> JoinAsync()
    {
        Task<Session> joining = null!;
        (_, IConnection host, _) = await EnterAsync((connection, _) => joining = Session.JoinOnDemandAsync(connection, Contract));
        await SendAsync(host, new Packet(Kind.Ready));
        return (await Soon(joining), host);
    }

    // Lets A in, up to the point where the host still has to say that A has everything. Watched is what A asked for with
    // that, and the number of each.
    private static async Task<(Task Entering, IConnection Host, Dictionary<string, long> Watched)> EnterAsync(
        Func<IConnection, CancellationToken, Task> enter)
    {
        (IConnection near, IConnection host) = Connections.Pair();
        Task entering = enter(near, CancellationToken.None);
        Packet join = await ReadAsync(host, Kind.Join);
        await SendAsync(host, new Packet(Kind.Welcome, Actor: "A", Detail: "known to A alone"));
        return (entering, host, ReadingSelection.Read(join.Data!));
    }

    private static Task SendAsync(IConnection host, Packet packet) => Soon(host.SendAsync(PacketFormat.Write(packet)).AsTask());

    private static async Task<Packet> ReadAsync(IConnection host, Kind kind, string target = "")
    {
        ReadOnlyMemory<byte>? message = await Soon(host.ReceiveAsync().AsTask(), $"{kind} {target}");
        Assert.IsNotNull(message, "The session has left.");
        Packet packet = PacketFormat.Read(message.Value.Span);
        Assert.AreEqual((kind, target), (packet.Kind, packet.Target));
        return packet;
    }
}
