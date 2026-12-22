using Fuju.Testing;
using static Fuju.Collaboration.Tests.CounterRoom;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>How a session hands on what reaches it: to every reading at one moment, and to every handler whatever another does.</summary>
[TestClass]
public sealed class ReadingTests
{
    // Two numbers the host always changes together, and one it withdraws while the participant is away.
    [TestMethod]
    public async Task WhatChangedWhileAwayIsShownAtOneMoment()
    {
        int number = 1;
        bool isOpen = true;
        await using var host = new Host("pair/1");
        host.Expose("left", Codecs.Int32, () => number, _ => true);
        host.Expose("right", Codecs.Int32, () => number, _ => true);
        host.Expose("closed", Codecs.Int32, () => 7, _ => isOpen);
        (IConnection near, IConnection far) = Connections.Pair();
        Task accepted = host.AcceptAsync(far, "A");
        await using Session session = await Soon(Session.JoinAsync(near, "pair/1"));
        await Soon(accepted);
        using Reading<int> left = session.Watch("left", Codecs.Int32), right = session.Watch("right", Codecs.Int32),
            closed = session.Watch("closed", Codecs.Int32);

        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += lost.SetResult;
        await near.DisposeAsync();
        await Soon(lost.Task);
        Assert.IsFalse(session.IsConnected);
        Assert.AreEqual((1, 1, 7), (left.Value, right.Value, closed.Value), "What was last confirmed stays.");
        Assert.IsTrue(closed.TryRead(out int value, out long version));
        Assert.AreEqual((7, closed.Version), (value, version));

        (number, isOpen) = (2, false);
        host.Refresh();
        var seen = new List<(int, int, bool)>();
        left.Changed += Look;
        right.Changed += Look;
        closed.Changed += Look;
        (near, far) = Connections.Pair();
        accepted = host.AcceptAsync(far, "A");
        await Soon(session.ReconnectAsync(near));
        await Soon(accepted);
        CollectionAssert.AreEqual(new[] { (2, 2, false), (2, 2, false), (2, 2, false) }, seen);
        Assert.IsFalse(closed.TryRead(out value, out version));
        Assert.AreEqual((0, 0L), (value, version));

        void Look() => seen.Add((left.Value, right.Value, closed.Available));
    }

    // A may come back after a lost connection, and still sees the last number. The host's no takes it away, before A hears
    // that nobody knows what became of the press: what A saw must not pass for the number as it is now.
    [TestMethod]
    public async Task ARefusedReturnTakesTheReadingsAwayBeforeAnythingElseIsSaid()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A");
        await Soon(a.Press().Completion);
        await room.Until(() => a.Sees(1));
        a.Wire.ToHost.Hold();
        a.Press();
        await a.Wire.CutAsync();
        await room.Until(() => a.Losses.Items.Length == 1);
        Assert.AreEqual((false, 1), (a.Session.IsConnected, a.Count.Value));

        var told = new Log<string>();
        a.Count.Changed += () => told.Add($"reading, {a.Count.Available}");
        a.Session.Completed += receipt => told.Add($"{receipt.Outcome}, {a.Count.Available}");
        room.Host.Forget("A");
        await room.RefuseAsync("A", async wire =>
        {
            try
            {
                await a.Session.ReconnectAsync(wire);
            }
            finally
            {
                told.Add($"refused, {a.Count.Available}");
            }
        });
        using Reading<int> later = a.Session.Watch(Target, Codecs.Int32);
        Assert.IsFalse(later.Available);

        // What has gone does not go again.
        later.Changed += () => told.Add("later");
        await a.Session.DisposeAsync();
        CollectionAssert.AreEqual(new[] { "reading, False", "Unknown, False", "refused, False" }, told.Items);
    }

    [TestMethod]
    public async Task AHandlerThatThrowsIsReportedAndKeepsNobodyElseWaiting()
    {
        await using var room = new CounterRoom();
        Person a = await room.JoinAsync("A");
        var faults = new Log<string>();
        var told = new Log<string>();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Session.Faulted += _ => throw new InvalidOperationException("Reporting fails too.");
        a.Session.Faulted += fault => faults.Add(fault.Message);
        a.Count.Changed += () => throw new InvalidOperationException("changed");
        a.Count.Changed += () => told.Add("changed");
        a.Session.Recorded += _ => throw new InvalidOperationException("recorded");
        a.Session.Recorded += _ => told.Add("recorded");
        a.Session.Completed += _ => throw new InvalidOperationException("completed");
        a.Session.Completed += _ => told.Add("completed");
        a.Session.Disconnected += () => throw new InvalidOperationException("lost");
        a.Session.Disconnected += () =>
        {
            told.Add("lost");
            lost.SetResult();
        };

        Assert.AreEqual(Outcome.Applied, (await Soon(a.Press().Completion)).Outcome);
        await a.Wire.CutAsync();
        await Soon(lost.Task);
        string[] all = ["changed", "recorded", "completed", "lost"];
        CollectionAssert.AreEquivalent(all, told.Items);
        CollectionAssert.AreEquivalent(all, faults.Items);
    }

    // State belongs to the window's thread, and development builds check that. An agent in the same process has no part in it.
    [TestMethod]
    public void AnAgentWithoutAWindowWorksBesideOne()
    {
        using UITest ui = UITest.Mount(() => Text("A window"));
        Task.Run(async () =>
        {
            await using var room = new CounterRoom();
            Person agent = await room.JoinAsync("agent");
            Assert.IsTrue(agent.Session.IsConnected);
            await Soon(agent.Press().Completion);
            await room.Until(() => agent.Sees(1));
            Assert.AreEqual(1, agent.Count.Value);
        }).GetAwaiter().GetResult();
    }
}
