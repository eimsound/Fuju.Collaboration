using System.Threading.Channels;
using static Fuju.Collaboration.Tests.CounterRoom;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// An application of both kinds of delivery: a canvas that several people draw on. Every point of a stroke counts, in its
/// order. Of a pointer only the newest place does. A point is a number here, counted by whoever draws.
/// </summary>
[TestClass]
public sealed class CanvasTests
{
    private const string Id = "canvas";
    private const int Steps = 20;

    private static readonly SharedChannel<int> StrokeChannel = new("strokes", Codecs.Int32);
    private static readonly SharedChannel<int> PointerChannel = new("pointers", Codecs.Int32, Delivery.Latest);

    // Ann and Ben draw at once, while nothing gets through to Ben. Cat opens the canvas in the middle of it.
    [TestMethod]
    public async Task EveryoneGetsTheSameDrawingAndTheNewestPointersInTheirOwnTime()
    {
        await using var room = new CounterRoom();
        _ = new Canvas(room.Host);
        Person ann = await room.JoinAsync("ann"), ben = await room.JoinAsync("ben", capacity: 1), cat = await room.JoinAsync("cat");
        View atAnn = await View.OpenAsync(ann), atBen = await View.OpenAsync(ben);
        var drawing = new List<(string Who, int Point)>();

        // First point by point, so that the host passes on every place of the pointers. Then all at once.
        ben.Wire.ToGuest.Hold();
        for (int point = 1; point <= Steps / 2; point++)
        {
            Draw(ann, point, point);
            Draw(ben, point, point);
            drawing.AddRange(await TakeAsync(atAnn.Strokes, 2));
        }
        Draw(ann, Steps / 2 + 1, Steps);
        Draw(ben, Steps / 2 + 1, Steps);
        View atCat = await View.OpenAsync(cat);
        drawing.AddRange(await TakeAsync(atAnn.Strokes, Steps));
        await FollowAsync(atAnn.Pointers, Steps, "ann", "ben");
        foreach (string who in new[] { "ann", "ben" })
        {
            int[] points = [.. drawing.Where(at => at.Who == who).Select(at => at.Point)];
            CollectionAssert.AreEqual(Enumerable.Range(1, Steps).ToArray(), points);
        }

        // What was there before Cat came and what was drawn since fit together, with no point missing or twice.
        CollectionAssert.AreEqual(drawing, await TakeAsync(atCat.Strokes, drawing.Count));

        // Ben has all of the drawing to catch up on, and hardly any of the places where the pointers were meanwhile.
        ben.Wire.ToGuest.Release();
        CollectionAssert.AreEqual(drawing, await TakeAsync(atBen.Strokes, drawing.Count));
        Assert.IsLessThan(Steps / 2, await FollowAsync(atBen.Pointers, Steps, "ann", "ben"));
    }

    // Ben is far behind when an operation takes the canvas away from him. The next one gives it back. Then he is behind
    // again when his place is given up, and someone else gets his name, whose session counts its subscriptions as his did.
    [TestMethod]
    public async Task WhoeverOpensTheCanvasAnewGetsNothingThatWaitedForAnOldSubscription()
    {
        await using var room = new CounterRoom();
        var canvas = new Canvas(room.Host);
        room.Rule = (_, amount) =>
        {
            canvas.MayLook = who => who != "ben" || amount > 0;
            return Decision.Done;
        };
        Person ann = await room.JoinAsync("ann"), ben = await room.JoinAsync("ben", capacity: 1);
        View atAnn = await View.OpenAsync(ann), first = await View.OpenAsync(ben);
        int drawn = 0;

        ben.Wire.ToGuest.Hold();
        await DrawAsync(Steps);
        await Soon(ann.Press(0).Completion);
        CollectionAssert.AreEqual(new[] { "ann" }, canvas.Strokes.Subscribers.ToArray());
        CollectionAssert.AreEqual(new[] { "ann" }, canvas.Pointers.Subscribers.ToArray());
        await DrawAsync(1); // While he may not look,
        await Soon(ann.Press(1).Completion);
        await DrawAsync(1); // and when he may again.
        ben.Wire.ToGuest.Release();
        View second = await OpenAnewAsync(ben);
        CollectionAssert.AreEqual(new[] { ChannelEnd.Denied, ChannelEnd.Denied }, first.Ends);
        int[] old = SentBeside(second, ben);
        Assert.IsLessThan(Steps, old.Length, "What waited was sent to someone who may not look.");
        Assert.IsTrue(old.All(point => point <= Steps), "The old subscription went on.");

        ben.Wire.ToGuest.Hold();
        await DrawAsync(Steps);
        room.Host.Forget("ben");
        Person other = await room.JoinAsync("ben");
        ben.Wire.ToGuest.Release();
        await room.Until(() => ben.Losses.Items.Length == 1);
        CollectionAssert.AreEqual(new[] { ChannelEnd.Disconnected, ChannelEnd.Disconnected }, second.Ends);
        Assert.IsEmpty(SentBeside(await OpenAnewAsync(other), other));

        // Ann draws on, and nothing of all this is her affair. What she sees herself has been passed on to everyone: an
        // answer from the host would not tell, since operations may go ahead of what waits on a channel.
        async Task DrawAsync(int count)
        {
            Draw(ann, drawn + 1, drawn + count);
            drawn += count;
            CollectionAssert.AreEqual(Drawing()[^count..], await TakeAsync(atAnn.Strokes, count));
            await FollowAsync(atAnn.Pointers, drawn, "ann");
        }

        // The drawing comes once, as it is, and of the pointers only what moves from now on.
        async Task<View> OpenAnewAsync(Person person)
        {
            View view = await View.OpenAsync(person);
            await DrawAsync(1);
            CollectionAssert.AreEqual(Drawing(), await TakeAsync(view.Strokes, drawn));
            Assert.AreEqual(1, await FollowAsync(view.Pointers, drawn, "ann"));
            return view;
        }

        (string Who, int Point)[] Drawing() => [.. Enumerable.Range(1, drawn).Select(point => ("ann", point))];
    }

    // The pointer goes to a place before the point is drawn there.
    private static void Draw(Person person, int from, int to)
    {
        for (int point = from; point <= to; point++)
            Assert.IsTrue(person.Session.Publish(PointerChannel, Id, point) && person.Session.Publish(StrokeChannel, Id, point));
    }

    private static async Task<(string Who, int Point)[]> TakeAsync(ChannelReader<(string Who, int Point)> arrived, int count)
    {
        var taken = new (string Who, int Point)[count];
        for (int index = 0; index < count; index++)
            taken[index] = await Soon(arrived.ReadAsync().AsTask(), $"point {index + 1} of {count}");
        return taken;
    }

    // Until everyone's pointer is where it was left. Returns how many places were shown on the way; none leads back.
    private static async Task<int> FollowAsync(ChannelReader<(string Who, int Point)> pointers, int last, params string[] everyone)
    {
        Dictionary<string, int> at = everyone.ToDictionary(who => who, _ => 0);
        int shown = 0;
        for (; at.Values.Any(point => point < last); shown++)
        {
            (string who, int point) = (await TakeAsync(pointers, 1))[0];
            Assert.IsGreaterThan(at[who], point);
            at[who] = point;
        }
        return shown;
    }

    // Points that were sent to someone, but not for this view. No other shows them: a session drops what it has no use for.
    // Messages keep their order, so what was sent before the newest that the view shows is among them.
    private static int[] SentBeside(View view, Person person) => [.. person.Wire.ToGuest.Seen.Items
        .Select(message => PacketFormat.Read(message))
        .Where(packet => packet.Kind == Kind.Message && !view.Numbers.Contains(packet.Id))
        .Select(packet => Codecs.Int32.Decode(packet.Data))];

    // The application at the host. It keeps the drawing for whoever opens the canvas later.
    private sealed class Canvas
    {
        private readonly Log<(string Who, int Point)> _drawing = new();

        public Canvas(Host host)
        {
            Strokes = host.Open(StrokeChannel, Id, who => MayLook(who), who => MayLook(who), (who, point) =>
            {
                _drawing.Add((who, point));
                Strokes!.Publish(point, who);
            });
            Strokes.Subscribed += who =>
            {
                foreach ((string by, int point) in _drawing.Items)
                    Strokes.SendTo(who, point, by);
            };
            Pointers = host.Open(PointerChannel, Id, who => MayLook(who), who => MayLook(who),
                (who, point) => Pointers!.Publish(point, who));
        }

        public HostChannel<int> Strokes { get; }

        public HostChannel<int> Pointers { get; }

        public Func<string, bool> MayLook { get; set; } = _ => true;
    }

    // One person's window on the canvas. What arrives waits for the test to take it.
    private sealed class View
    {
        private readonly Channel<(string Who, int Point)> _strokes = Channel.CreateUnbounded<(string Who, int Point)>();
        private readonly Channel<(string Who, int Point)> _pointers = Channel.CreateUnbounded<(string Who, int Point)>();
        private ChannelSubscription[] _subscriptions = [];

        public ChannelReader<(string Who, int Point)> Strokes => _strokes.Reader;

        public ChannelReader<(string Who, int Point)> Pointers => _pointers.Reader;

        public long[] Numbers => [.. _subscriptions.Select(subscription => subscription.Number)];

        public ChannelEnd[] Ends => [.. _subscriptions.Select(subscription => subscription.End)];

        public static async Task<View> OpenAsync(Person person)
        {
            var view = new View();
            view._subscriptions =
            [
                await Soon(person.Session.SubscribeAsync(StrokeChannel, Id, (who, point) => view._strokes.Writer.TryWrite((who, point)))),
                await Soon(person.Session.SubscribeAsync(PointerChannel, Id, (who, point) => view._pointers.Writer.TryWrite((who, point)))),
            ];
            return view;
        }
    }
}
