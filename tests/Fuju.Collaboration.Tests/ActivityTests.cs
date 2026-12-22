using System.Collections.Concurrent;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// People working side by side on one shared content. The content is a single number, its length. Each opening of it is
/// an activity the host application runs: it has its own place in the content, and its own list of who may see it, move
/// it and close it.
/// </summary>
[TestClass]
public sealed class ActivityTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow("A")]
    [DataRow("B")]
    public async Task EveryOpeningKeepsItsOwnPlaceInTheSharedContent(string atHost)
    {
        await using var room = new Room(TestContext.CancellationToken);
        await using Session a = await room.JoinAsync("A", atHost == "A");
        await using Session b = await room.JoinAsync("B", atHost == "B");
        string first = await OpenAsync(a, "first");
        string second = await OpenAsync(a, "second");
        string theirs = await OpenAsync(b, "first");
        using Reading<int> place = a.Watch(first, Codecs.Int32);
        using Reading<int> lengthForA = a.Watch(Room.Content, Codecs.Int32);
        using Reading<int> lengthForB = b.Watch(Room.Content, Codecs.Int32);

        // One opening goes on while the other two step and start over, nobody waiting for anybody.
        List<int> places = [];
        for (int round = 0; round < 3; round++)
        {
            Request[] others = [Step(b, theirs), Restart(b, theirs), Step(a, second), Restart(a, second)];
            places.Add(await PlaceAfter(Step(a, first), place));
            await Expect(Outcome.Applied, others);
        }
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, places);
        await Expect(Outcome.Rejected, Step(a, first));

        // Longer content is there for everyone, and moves nobody.
        await Expect(Outcome.Applied, b.Send(Room.Content, "extend", Codecs.Int32, 1));
        await Until(lengthForA, () => lengthForA.Value == 4);
        await Until(lengthForB, () => lengthForB.Value == 4);
        Assert.AreEqual((3, 0, 0), (room.PlaceOf(first), room.PlaceOf(second), room.PlaceOf(theirs)));
        Assert.AreEqual(4, await PlaceAfter(Step(a, first), place));
    }

    [TestMethod]
    public async Task SeeingMovingAndClosingAnOpeningAreGrantedSeparately()
    {
        await using var room = new Room(TestContext.CancellationToken);
        await using Session a = await room.JoinAsync("A", atHost: true);
        await using Session b = await room.JoinAsync("B", atHost: false);
        string activity = await OpenAsync(a, "first");
        string other = await OpenAsync(a, "second");
        using Reading<int> owners = a.Watch(activity, Codecs.Int32);
        using Reading<int> guests = b.Watch(activity, Codecs.Int32);
        Assert.AreEqual(1, await PlaceAfter(Step(a, activity), owners));

        // B can work out the target too, and that alone allows B nothing.
        await Expect(Outcome.Rejected, Step(b, activity), Restart(b, activity), Close(b, activity));
        Assert.IsFalse(guests.Available);

        room.Grant(activity, "B", Right.See);
        await Until(guests, () => guests.Available);
        Assert.AreEqual(1, guests.Value);
        await Expect(Outcome.Rejected, Step(b, activity), Restart(b, activity), Close(b, activity));

        room.Grant(activity, "B", Right.See | Right.Move);
        Assert.AreEqual(2, await PlaceAfter(Step(b, activity), guests));
        await Until(owners, () => owners.Value == 2);
        await Expect(Outcome.Rejected, Close(b, activity));

        // Who may only close it no longer sees where it is.
        room.Grant(activity, "B", Right.Close);
        await Until(guests, () => !guests.Available);
        await Expect(Outcome.Rejected, Step(b, activity), Restart(b, activity));
        Assert.AreEqual(2, room.PlaceOf(activity));
        await Expect(Outcome.Applied, Close(b, activity));

        // It is closed for its owner too, whose other opening goes on.
        await Until(owners, () => !owners.Available);
        await Expect(Outcome.Rejected, Step(a, activity));
        await Expect(Outcome.Applied, Step(a, other));
        Assert.AreEqual((2, 1), (room.PlaceOf(activity), room.PlaceOf(other)));
    }

    [TestMethod]
    public async Task ARequestForAClosedOpeningLeavesTheOneReopenedUnderItsNameAlone()
    {
        await using var room = new Room(TestContext.CancellationToken);
        await using Session a = await room.JoinAsync("A", atHost: false);
        await using Session b = await room.JoinAsync("B", atHost: false);
        string closed = await OpenAsync(a, "first");
        room.Grant(closed, "B", Right.See | Right.Move);
        using Reading<int> before = a.Watch(closed, Codecs.Int32);
        Assert.AreEqual(1, await PlaceAfter(Step(a, closed), before));

        // Both steps leave while the host is still closing it. A's requests run in the order A sent them, so A's step has
        // its turn when the name is in use again.
        Task<string>? reopening = null;
        Request[] late = [];
        room.Closing = () =>
        {
            reopening = OpenAsync(a, "first");
            late = [Step(a, closed), Step(b, closed)];
        };
        await Expect(Outcome.Applied, Close(a, closed));
        await Until(before, () => !before.Available);
        string reopened = await reopening!;
        await Expect(Outcome.Rejected, late);
        Assert.AreNotEqual(closed, reopened);

        // What B was allowed on the closed one, B is not allowed on this one.
        await Expect(Outcome.Rejected, Step(b, reopened));

        using Reading<int> after = a.Watch(reopened, Codecs.Int32);
        await Until(after, () => after.Available);
        Assert.AreEqual(0, after.Value);
        Assert.AreEqual(1, await PlaceAfter(Step(a, reopened), after));
        Assert.IsFalse(before.Available);
        Assert.AreEqual((1, 1), (room.PlaceOf(closed), room.PlaceOf(reopened)));
    }

    /// <summary>
    /// The target of an opening, as both ends have agreed: who asked for it, and the number of their request. Whoever asked
    /// can tell it without the host. No other opening ever has it, whatever name that is opened under, because the host
    /// gives a participant's name to one participation only.
    /// </summary>
    private static string TargetOf(string participant, long request) => $"activity/{participant}/{request}";

    /// <summary>Opens the content under a name, with nothing at hand that a guest in another process would not have.</summary>
    private async Task<string> OpenAsync(Session who, string name)
    {
        Request request = who.Send(Room.Content, "open", Codecs.String, name);
        await Expect(Outcome.Applied, request);
        return TargetOf(who.Participant, request.Number);
    }

    private static Request Step(Session who, string target) => who.Send(target, "step", Codecs.Int32, 1);

    private static Request Restart(Session who, string target) => who.Send(target, "go", Codecs.Int32, 0);

    private static Request Close(Session who, string target) => who.Send(target, "close", Codecs.Int32, 0);

    private async Task Expect(Outcome outcome, params Request[] requests)
    {
        foreach (Request request in requests)
        {
            Receipt receipt = await request.Completion.WaitAsync(TestContext.CancellationToken);
            Assert.AreEqual(outcome, receipt.Outcome, receipt.Reason);
        }
    }

    /// <summary>The place shown once the reading has caught up with the answer.</summary>
    private async Task<int> PlaceAfter(Request request, Reading<int> place)
    {
        Receipt receipt = await request.Completion.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(Outcome.Applied, receipt.Outcome, receipt.Reason);
        Assert.IsNotNull(receipt.RequiredVersion);
        await Until(place, () => place.Available && place.Version >= receipt.RequiredVersion);
        return place.Value;
    }

    private async Task Until(Reading<int> reading, Func<bool> condition)
    {
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look()
        {
            if (condition())
                met.TrySetResult();
        }
        reading.Changed += Look;
        try
        {
            Look();
            await met.Task.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            reading.Changed -= Look;
        }
    }

    [Flags]
    private enum Right
    {
        See = 1,
        Move = 2,
        Close = 4,
    }

    /// <summary>One opening, as the host application keeps it.</summary>
    private sealed class Activity(string owner)
    {
        // Changed by the test while the host may be asking.
        private readonly ConcurrentDictionary<string, Right> _rights = new() { [owner] = Right.See | Right.Move | Right.Close };

        public int Place { get; set; }

        public void Grant(string who, Right right) => _rights[who] = right;

        public bool Allows(string who, Right right) => (_rights.GetValueOrDefault(who) & right) == right;
    }

    /// <summary>The host application.</summary>
    private sealed class Room : IAsyncDisposable
    {
        public const string Content = "content";

        private const string Contract = "room/1";

        private readonly Host _host = new(Contract);
        private readonly Dictionary<string, Activity> _activities = []; // By target, the closed ones too.
        private readonly HashSet<string> _names = []; // Owner and name of what is open. Closing it frees the name.
        private readonly CancellationToken _cancellation;
        private int _length = 3;

        public Room(CancellationToken cancellation)
        {
            _cancellation = cancellation;
            _host.Expose(Content, Codecs.Int32, () => _length, _ => true)
                .On("extend", Codecs.Int32, _ => true, (_, items) =>
                {
                    _length += items;
                    return Decision.Done;
                })
                .On("open", Codecs.String, _ => true, Open);
        }

        /// <summary>Runs in the operation that closes an opening, before the target goes.</summary>
        public Action? Closing { get; set; }

        public ValueTask DisposeAsync() => _host.DisposeAsync();

        public async Task<Session> JoinAsync(string who, bool atHost)
        {
            if (atHost)
                return await _host.JoinLocalAsync(who, _cancellation);
            (IConnection host, IConnection guest) = Connections.Pair();
            Task accepted = _host.AcceptAsync(host, who, _cancellation);
            Session session = await Session.JoinAsync(guest, Contract, _cancellation);
            await accepted;
            return session;
        }

        public void Grant(string target, string who, Right right)
        {
            _activities[target].Grant(who, right);
            _host.Refresh();
        }

        /// <summary>The place the host has for an opening, closed or not.</summary>
        public int PlaceOf(string target) => _activities[target].Place;

        private Decision Open(Invocation by, string name)
        {
            name = $"{by.Actor}/{name}";
            if (!_names.Add(name))
                return Decision.Reject("in use");
            string target = TargetOf(by.Actor, by.Number);
            var activity = new Activity(by.Actor);
            Publication<int> publication =
                _host.Expose(target, Codecs.Int32, () => activity.Place, who => activity.Allows(who, Right.See));
            publication
                .On("step", Codecs.Int32, who => activity.Allows(who, Right.Move), (_, items) =>
                {
                    if (activity.Place + items > _length)
                        return Decision.Reject("the end");
                    activity.Place += items;
                    return Decision.Done;
                })
                .On("go", Codecs.Int32, who => activity.Allows(who, Right.Move), (_, place) =>
                {
                    activity.Place = place;
                    return Decision.Done;
                })
                .On("close", Codecs.Int32, who => activity.Allows(who, Right.Close), (_, _) =>
                {
                    Closing?.Invoke();
                    publication.Dispose();
                    _names.Remove(name);
                    return Decision.Done;
                });
            _activities.Add(target, activity);
            return Decision.Done;
        }
    }
}
