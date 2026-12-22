using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// Presence over real sessions: people around one number with a button that adds one. The host has no window, so its
/// functions run on whatever thread brings the work. The devices share one thread that takes work in turn, as an
/// application's does.
/// </summary>
[TestClass]
public sealed class PresenceChannelTests
{
    [TestMethod]
    public void PeopleSeeAndFollowEachOtherAndEachGetsOnlyWhatTheyMaySee() => OnOneThread(async () =>
    {
        await using var room = new Room((who, place) => who != "ben" || place.Item != "draft");
        Device ada = await room.JoinAsync("ada"), ben = await room.JoinAsync("ben"), eve = await room.JoinAsync("eve");
        ada.At("count");
        ben.At("add");
        await Until(() => ben.Other(ada)?.View.State == ViewState.Unknown && ben.Other(ada)?.Selection.Count == 1
            && ada.Other(ben)?.Selection.Count == 1);
        Participant shown = ben.Other(ada)!;
        Assert.AreEqual("Ada", shown.Name, "The host says who she is, not her device.");
        Assert.AreEqual(new Place("panel", "count", 0.5, 0.25) { Page = "home" }, shown.Pointer);
        Assert.AreEqual(new Place("panel", "count") { Page = "home" }, shown.Active);
        Assert.AreEqual(new SharedSelection("panel", "count", 1, 2) { Page = "home" }, shown.Selection.Single());
        Assert.AreEqual("add", ada.Other(ben)!.Pointer?.Item);

        ben.Window.Follow(shown);
        eve.Window.Follow(eve.Other(ada)!);
        await Until(() => ben.Window.FollowStatus == FollowStatus.Following && eve.Window.FollowStatus == FollowStatus.Following);
        Assert.AreEqual(AreaView.AtItem("panel", "count", 0, 0.75), ben.Area.Goal);
        CollectionAssert.AreEquivalent(new[] { "ben", "eve" }, ada.People.Local!.Followers.Select(who => who.Id).ToArray());

        // Eve may see what Ada turns to and Ben may not: it does not even reach his device.
        ada.At("draft");
        ada.People.Local!.Status = "Drafting";
        await Until(() => eve.Area.Goal?.Item == "draft" && eve.Other(ada)!.Pointer?.Item == "draft"
            && ben.Other(ada)!.Status == "Drafting" && ben.Area.Goal is null);
        Assert.IsNull(shown.Pointer);
        Assert.IsNull(shown.Active);
        Assert.AreEqual(0, shown.Selection.Count);
        Assert.IsTrue(eve.FromHost.Carried("draft"));
        Assert.IsFalse(ben.FromHost.Carried("draft"));

        // A private page takes everything down everywhere, and its name does not leave the device.
        ada.Window.SetPage("diary", isPrivate: true);
        ada.At("count");
        await Until(() => ben.Window.FollowStatus == FollowStatus.Unavailable && eve.Window.FollowStatus == FollowStatus.Unavailable
            && eve.Other(ada)!.Pointer is null && eve.Other(ada)!.Selection.Count == 0);
        Assert.AreEqual(SharedView.None, shown.View);
        Assert.IsFalse(ada.ToHost.Carried("diary"));
    });

    [TestMethod]
    public void NobodySpeaksForSomeoneElseOrStaysOnceTheHostSaysNo() => OnOneThread(async () =>
    {
        bool open = true;
        await using var room = new Room((who, place) => who != "ben" || place.Item != "count" || Volatile.Read(ref open));
        Device ada = await room.JoinAsync("ada"), ben = await room.JoinAsync("ben"), eve = await room.JoinAsync("eve");
        ada.At("count");
        ben.At("add");
        await Until(() => eve.Other(ada)?.Selection.Count == 1 && eve.Other(ben)?.Selection.Count == 1 && ben.Other(ada)?.Selection.Count == 1);

        // Ben's program claims to know where Ada is. What it says after that has arrived, so this has too.
        Assert.IsTrue(ben.Session.Publish(PresenceChannel.Shared, PresenceChannel.Own[(int)PresencePart.Pointer], new PresenceUpdate
        {
            Participant = "ada",
            Part = PresencePart.Pointer,
            Version = long.MaxValue,
            Pointer = new Place("panel", "forged"),
        }));
        ben.People.Local!.Status = "Honest";
        await Until(() => eve.Other(ben)!.Status == "Honest");
        Assert.IsTrue(ben.ToHost.Carried("forged"));
        Assert.IsFalse(eve.FromHost.Carried("forged"));
        Assert.AreEqual("count", eve.Other(ada)!.Pointer?.Item);

        // What he may not see any more goes, though Ada does nothing.
        Volatile.Write(ref open, false);
        room.Presence.Refresh();
        await Until(() => ben.Other(ada) is { Pointer: null, Active: null, Selection.Count: 0 });
        Volatile.Write(ref open, true);
        room.Presence.Refresh();
        await Until(() => ben.Other(ada) is { Pointer: not null, Active: not null, Selection.Count: 1 });

        // Without the host's word he sees nobody and nobody sees him.
        room.Names.TryRemove("ben", out _);
        room.Presence.Refresh();
        await Until(() => ben.Sharing.End == ChannelEnd.Denied && ada.Other(ben) is null && eve.Other(ben) is null);
        Assert.AreSame(ben.People.Local, ben.People.All.Single());
        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(ben.ShareAsync);
        Assert.AreEqual(ChannelEnd.Denied, refused.Reason);

        // Permitted again he has to come himself, and then meets everybody as they are now.
        room.Names["ben"] = "Benjamin";
        await ben.ShareAsync();
        await Until(() => ada.Other(ben)?.Pointer?.Item == "add" && ben.Other(ada)?.Pointer?.Item == "count");
        Assert.AreEqual("Benjamin", ada.Other(ben)!.Name);
    });

    [TestMethod]
    public void AfterAReconnectionOnlyWhatIsTrueNowIsShown() => OnOneThread(async () =>
    {
        await using var room = new Room();
        Device ada = await room.JoinAsync("ada"), ben = await room.JoinAsync("ben"), eve = await room.JoinAsync("eve");
        ada.At("count");
        ben.At("add");
        eve.At("count");
        await Until(() => ada.Other(ben)?.Selection.Count == 1 && ben.Other(ada)?.Selection.Count == 1 && ben.Other(eve)?.Selection.Count == 1);
        ben.Window.Follow(ben.Other(ada)!);
        await Until(() => ben.Window.FollowStatus == FollowStatus.Following);

        await ben.FromHost.DisposeAsync();
        await Until(() => ben.Sharing.End == ChannelEnd.Disconnected
            && ada.Other(ben) is { IsConnected: false, Pointer: null, Active: null, Selection.Count: 0 });
        Assert.IsNull(ben.Other(ada)!.Pointer);
        Assert.AreEqual(FollowStatus.Disconnected, ben.Window.FollowStatus);

        // Meanwhile Ada leaves the number, Eve leaves for good, and Ben moves on.
        ada.Area.Pointer = null;
        room.Names.TryRemove("eve", out _);
        room.Presence.Refresh();
        ben.At("count");
        await Until(() => ada.Other(eve) is null);

        await room.ReturnAsync(ben);
        await Until(() => ben.Window.FollowStatus == FollowStatus.Following && ada.Other(ben)?.Pointer is not null && ben.Other(eve) is null);
        Assert.AreEqual("count", ada.Other(ben)!.Pointer?.Item);
        Assert.IsNull(ben.Other(ada)!.Pointer);
        Assert.AreEqual(1, ben.Other(ada)!.Selection.Count);

        // Sharing again takes the place of the sharing before, also when that one is given up only afterwards.
        ChannelSubscription earlier = ben.Sharing;
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
            ben.Session.SharePresenceAsync(ben.People, new CancellationToken(canceled: true)));
        Assert.IsTrue(earlier.IsActive);
        await ben.ShareAsync();
        Assert.AreEqual(ChannelEnd.Left, earlier.End);
        await earlier.DisposeAsync();
        ben.At("add");
        await Until(() => ada.Other(ben)!.Pointer?.Item == "add");
    });

    [TestMethod]
    public void AfterAStallTheNewestOfEverythingArrivesAndNothingThatIsOver() => OnOneThread(async () =>
    {
        bool open = true;
        await using var room = new Room((who, place) => who != "ben" || place.Item != "draft" || Volatile.Read(ref open), capacity: 24);
        Device ada = await room.JoinAsync("ada"), ben = await room.JoinAsync("ben"), eve = await room.JoinAsync("eve");
        eve.At("count");
        await Until(() => ben.Other(eve)?.Selection.Count == 1 && ada.Other(eve)?.Selection.Count == 1);
        ben.FromHost.Hold();
        ben.ToHost.Hold();
        int before = ben.FromHost.Messages;
        ada.People.Local!.Status = "First"; // The connection has this one already when the others begin to wait.
        await Until(() => eve.Other(ada)!.Status == "First");

        // Ada is where Ben may see her, and then he may not. Eve moves, is taken out and comes back without a pointer.
        ada.At("draft");
        eve.At("late");
        await Until(() => eve.Other(ada)!.Selection.Count == 1 && ada.Other(eve)!.Selection.Single().Item == "late");
        room.Names.TryRemove("eve", out _);
        room.Presence.Refresh();
        await Until(() => ada.Other(eve) is null);
        Volatile.Write(ref open, false);
        room.Names["eve"] = "Eve";
        room.Presence.Refresh();
        eve.At("count");
        eve.Area.Pointer = null;
        eve.Area.Selection = [];
        await eve.ShareAsync();
        await Until(() => ada.Other(eve)?.Active is not null && eve.Other(ada)?.Selection.Count == 1);

        // More changes than may wait for one participant, in every part, both ways.
        for (int i = 1; i <= 40; i++)
        {
            ada.At("count", x: i / 100.0);
            ada.People.Local!.Status = $"Step {i}";
            ben.At("add", x: i / 100.0);
            ben.People.Local!.Status = $"Step {i}";
            await Until(() => eve.Other(ada)!.Status == $"Step {i}" && eve.Other(ada)!.Pointer?.X == i / 100.0);
        }

        ben.FromHost.Release();
        ben.ToHost.Release();
        await Until(() => ben.Other(ada) is { Status: "Step 40", Pointer.X: 0.4, Selection.Count: 1 }
            && ada.Other(ben) is { Status: "Step 40", Pointer.X: 0.4, Selection.Count: 1 }
            && ben.Other(eve) is { Pointer: null, Selection.Count: 0, Active: not null });
        Assert.AreEqual(ChannelEnd.None, ben.Sharing.End);
        Assert.IsLessThan(24, ben.FromHost.Messages - before);
        Assert.IsFalse(ben.FromHost.Carried("draft"));
        Assert.IsFalse(ben.FromHost.Carried("late"));
        Assert.IsTrue(eve.FromHost.Carried("draft"));
        Assert.IsTrue(ada.FromHost.Carried("late"));
    });

    [TestMethod]
    public void WhoCannotSaySomethingIsTakenDownRatherThanLeftAsTheyWere() => OnOneThread(async () =>
    {
        await using var room = new Room();
        Device ada = await room.JoinAsync("ada"), ben = await room.JoinAsync("ben", maxMessageBytes: 2000);
        ben.At("add");
        await Until(() => ada.Other(ben)?.Selection.Count == 1);

        ben.People.Local!.Status = new string('x', 2000);
        await Until(() => ada.Other(ben) is { IsConnected: false, Pointer: null, Active: null, Selection.Count: 0 });
        Assert.AreEqual(ChannelEnd.Behind, ben.Sharing.End);

        ben.People.Local!.Status = null;
        await ben.ShareAsync();
        await Until(() => ada.Other(ben) is { IsConnected: true, Selection.Count: 1 });
    });

    [TestMethod]
    public void ThePersonAtTheHostTakesPartAndNobodyElseCanBeThem() => OnOneThread(async () =>
    {
        // Here the host runs on the thread of the person's own window.
        var host = new Host("count/1");
        var people = new Participants("hana", "Hana");
        SharedWindow window = people.OpenWindow();
        window.SetPage("home");
        SharedArea area = window.Share("panel");
        HostPresence presence = host.SharePresence(people, who => who);
        await using Session ada = await host.JoinLocalAsync("ada"), impostor = await host.JoinLocalAsync("hana");
        var device = new Device(ada);
        await device.ShareAsync();
        device.At("count");
        area.Pointer = new Place("panel", "add");
        area.View = AreaView.AtItem("panel", "add");
        await Until(() => people.Find("ada")?.Pointer?.Item == "count" && device.People.Find("hana")?.Pointer?.Item == "add");

        device.Window.Follow(device.People.Find("hana")!);
        await Until(() => device.Area.Goal?.Item == "add");
        Assert.AreEqual("ada", people.Local!.Followers.Single().Id);

        var refused = await Assert.ThrowsExactlyAsync<ChannelException>(() => new Device(impostor).ShareAsync());
        Assert.AreEqual(ChannelEnd.Denied, refused.Reason);

        presence.Dispose();
        await Until(() => device.Sharing.End == ChannelEnd.Closed);
        Assert.IsNull(people.Find("ada")!.Pointer);
        Assert.IsNull(device.People.Find("hana")!.Pointer);
        Assert.AreEqual(FollowStatus.Disconnected, device.Window.FollowStatus);

        // The host can share again. Once it is gone itself, nobody's pointer stays behind in the window.
        presence = host.SharePresence(people, who => who);
        await device.ShareAsync();
        await Until(() => people.Find("ada")!.Pointer is not null);
        await host.DisposeAsync();
        presence.Dispose();
        Assert.IsNull(people.Find("ada")!.Pointer);
    });

    [TestMethod]
    public void WhatIsNotAnUpdateIsRefused()
    {
        ICodec<PresenceUpdate> codec = PresenceChannel.Shared.Codec;
        var place = new Place("panel", "count", 0.5, 0.25) { Page = "home" };
        PresenceUpdate[] updates =
        [
            new() { Participant = "ada", Version = 1, Name = "Ada", IsConnected = true, Status = "Adding", Following = ["ben", "eve"] },
            new() { Participant = "ada", Version = 2, Part = PresencePart.Pointer, Pointer = place },
            new() { Participant = "ada", Version = 3, Part = PresencePart.Selection, Selection = [new("panel", "count", 1, 2)] },
            new() { Participant = "ada", Version = 4, Part = PresencePart.View, View = new("home", AreaView.Region("panel", 1, 2, 3, 4)) },
        ];
        foreach (PresenceUpdate update in updates)
        {
            byte[] data = codec.Encode(update);
            CollectionAssert.AreEqual(data, codec.Encode(codec.Decode(data)));
            for (int length = 0; length < data.Length; length++)
                Assert.ThrowsExactly<FormatException>(() => codec.Decode(data.AsSpan(0, length)));
            Assert.ThrowsExactly<FormatException>(() => codec.Decode([.. data, 0]));
        }
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static async Task Until(Func<bool> reached, [CallerArgumentExpression(nameof(reached))] string what = "")
    {
        long start = Environment.TickCount64;
        while (!reached())
        {
            if (Environment.TickCount64 - start > Patience.TotalMilliseconds)
                Assert.Fail($"Waited in vain for {what}");
            await Task.Delay(1);
        }
    }

    // Runs a test on this thread, and everything it awaits or is told.
    private static void OnOneThread(Func<Task> test)
    {
        SynchronizationContext? before = SynchronizationContext.Current;
        var thread = new OneThread();
        SynchronizationContext.SetSynchronizationContext(thread);
        try
        {
            thread.Run(test());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private sealed class OneThread : SynchronizationContext
    {
        private readonly Channel<(SendOrPostCallback Callback, object? State)> _work =
            Channel.CreateUnbounded<(SendOrPostCallback, object?)>();

        public override void Post(SendOrPostCallback d, object? state) => _work.Writer.TryWrite((d, state));

        public void Run(Task task)
        {
            task.ContinueWith(_ => _work.Writer.Complete(), TaskScheduler.Default);
            while (_work.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_work.Reader.TryRead(out (SendOrPostCallback Callback, object? State) next))
                    next.Callback(next.State);
            }

            task.GetAwaiter().GetResult();
        }
    }

    private sealed class Room : IAsyncDisposable
    {
        private const string Contract = "count/1";

        private readonly List<Device> _devices = [];
        private readonly ConcurrentQueue<Exception> _faults = new();

        public Room(Func<string, Place, bool>? canSee = null, int capacity = 256)
        {
            // Not where the devices are, whose context it would take for its own.
            Host = Task.Run(() => new Host(Contract, capacity)).GetAwaiter().GetResult();
            Host.Faulted += _faults.Enqueue;
            Presence = Host.SharePresence(new Participants(canSee), who => Names.GetValueOrDefault(who));
        }

        public Host Host { get; }

        public HostPresence Presence { get; }

        public ConcurrentDictionary<string, string> Names { get; } = new() { ["ada"] = "Ada", ["ben"] = "Ben", ["eve"] = "Eve" };

        public async Task<Device> JoinAsync(string id, int maxMessageBytes = 1 << 16)
        {
            var (fromHost, toHost) = Pair(maxMessageBytes);
            Task accepting = Host.AcceptAsync(fromHost, id);
            var device = new Device(await Session.JoinAsync(toHost, Contract)) { FromHost = fromHost, ToHost = toHost };
            await accepting;
            _devices.Add(device);
            await device.ShareAsync();
            return device;
        }

        public async Task ReturnAsync(Device device)
        {
            (device.FromHost, device.ToHost) = Pair();
            Task accepting = Host.AcceptAsync(device.FromHost, device.Session.Participant);
            await device.Session.ReconnectAsync(device.ToHost);
            await accepting;
            await device.ShareAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (Device device in _devices)
                await device.Session.DisposeAsync();
            Presence.Dispose();
            await Host.DisposeAsync();
            Assert.IsEmpty(_faults);
        }

        private static (Wire FromHost, Wire ToHost) Pair(int maxMessageBytes = 1 << 16)
        {
            var (first, second) = Connections.Pair(maxMessageBytes: maxMessageBytes);
            return (new Wire(first), new Wire(second));
        }
    }

    /// <summary>One person's application, with a window on the page "home" that shares the number and its button.</summary>
    private sealed class Device
    {
        public Device(Session session)
        {
            Session = session;
            People = new Participants(session.Participant, "Somebody else");
            Window = People.OpenWindow();
            Window.SetPage("home");
            Area = Window.Share("panel");
        }

        public Session Session { get; }

        public Participants People { get; }

        public SharedWindow Window { get; }

        public SharedArea Area { get; }

        public ChannelSubscription Sharing { get; private set; } = null!;

        /// <summary>The host's end of the connection. A person at the host's own device has none.</summary>
        public Wire FromHost { get; set; } = null!;

        public Wire ToHost { get; set; } = null!;

        public async Task ShareAsync() => Sharing = await Session.SharePresenceAsync(People);

        public Participant? Other(Device device) => People.Find(device.Session.Participant);

        public void At(string item, double x = 0.5)
        {
            Area.Pointer = new Place("panel", item, x, 0.25);
            Area.Active = item;
            Area.Selection = [new SharedSelection("panel", item, 1, 2)];
            Area.View = AreaView.AtItem("panel", item, 0, 0.75);
        }
    }

    /// <summary>One end of a connection, and what left through it. It can stall.</summary>
    private sealed class Wire(IConnection connection) : IConnection
    {
        private readonly ConcurrentQueue<byte[]> _sent = new();
        private volatile TaskCompletionSource? _held;

        public int MaxMessageBytes => connection.MaxMessageBytes;

        public int Messages => _sent.Count;

        public bool Carried(string text) => _sent.Any(message => message.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

        public void Hold() => _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _held?.TrySetResult();

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            if (_held is { } held)
                await held.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            _sent.Enqueue(message.ToArray());
            await connection.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            connection.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
