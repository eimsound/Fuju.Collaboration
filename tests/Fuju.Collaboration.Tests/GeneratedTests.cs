using Fuju.Testing;

namespace Fuju.Collaboration.Tests;

/// <summary>One number and its label, declared as an interface that knows nothing of who keeps it.</summary>
[Shared]
public interface ICounter
{
    int Value { get; }

    string Label { get; }

    void Add(int amount);

    void Rename(string label);

    void Reset();
}

/// <summary>One number, declared by the model that keeps it.</summary>
public sealed partial class Tally : Observable
{
    [State, Shared] public partial long Value { get; private set; }

    [Operation] public void Add(long amount) => Value += amount;

    /// <summary>A change that nobody asked for. It is not marked, so participants have no such operation.</summary>
    public void Correct(long value) => Value = value;
}

/// <summary>A lamp that participants turn on and off, and the host's own application too.</summary>
public sealed partial class Lamp : Observable
{
    [State, Shared] public partial bool IsOn { get; set; }

    [Operation] public void Turn(bool on) => IsOn = on;
}

/// <summary>
/// What the application's own models derive from, shared or not: each step is kept with who took it, and can be undone.
/// </summary>
public abstract class Undoable : Observable
{
    private readonly List<(string By, Action Undo)> _steps = [];

    /// <summary>Who took the steps that can still be undone, the latest last.</summary>
    public string[] History => [.. _steps.Select(step => step.By)];

    /// <summary>Undoes the latest step of one person, and leaves what others did since.</summary>
    /// <returns>Whether there was one.</returns>
    public bool Undo(string by)
    {
        int latest = _steps.FindLastIndex(step => step.By == by);
        if (latest < 0)
            return false;
        _steps[latest].Undo();
        _steps.RemoveAt(latest);
        return true;
    }

    protected void Keep(string by, Action undo) => _steps.Add((by, undo));
}

/// <summary>A model with a base class of its own. To share it, only its reading was marked.</summary>
public sealed partial class Ledger : Undoable
{
    [State, Shared] public partial int Total { get; private set; }

    public void Add(string by, int amount)
    {
        Total += amount;
        Keep(by, () => Total -= amount);
    }
}

/// <summary>What is generated for the two declarations, used as an application uses it.</summary>
[TestClass]
public sealed class GeneratedTests
{
    [TestMethod]
    public async Task AnInterfaceIsUsedAlikeOnBothEnds()
    {
        var counter = new Counter();
        await using var host = new Host("generated/1");
        using var published = host.ExposeCounter("counter", counter, canRead: _ => true,
            canInvoke: (who, action) => who == "ada" || action != nameof(ICounter.Reset));
        await using Session ada = await host.JoinLocalAsync("ada");
        await using Session ben = await JoinAsync(host, "ben");
        using CounterProxy adas = ada.OpenCounter("counter");
        using CounterProxy bens = ben.OpenCounter("counter");

        // Through the interface, as an interface written once for both ends does.
        foreach (ICounter view in new ICounter[] { adas, bens })
            view.Add(1);
        Assert.AreEqual(Outcome.Applied, (await bens.Rename("total").Completion).Outcome);
        await Reaches(adas.Reading, () => adas is { Value: 2, Label: "total" });
        await Reaches(bens.Reading, () => bens is { Value: 2, Label: "total" });

        // The host is asked about each operation by its name.
        Assert.AreEqual(Outcome.Rejected, (await bens.Reset().Completion).Outcome);
        Assert.AreEqual(2, counter.Value);
        Assert.AreEqual(Outcome.Applied, (await adas.Reset().Completion).Outcome);
        await Reaches(bens.Reading, () => bens.Value == 0);
    }

    [TestMethod]
    public async Task AModelSharesWhatItMarks()
    {
        var tally = new Tally();
        await using var host = new Host("generated/1");
        using var published = host.ExposeTally("tally", tally, canRead: _ => true, canInvoke: (_, _) => true);
        await using Session ben = await JoinAsync(host, "ben");
        using TallyProxy view = ben.OpenTally("tally");

        const long amount = 5_000_000_000;
        Assert.AreEqual(Outcome.Applied, (await view.Add(amount).Completion).Outcome);
        await Reaches(view.Reading, () => view.Value == amount);

        // A participant can ask by name even for a method the proxy does not offer.
        Request correction = ben.Send("tally", nameof(Tally.Correct), Codecs.Int64, 7L);
        Assert.AreEqual(Outcome.Rejected, (await correction.Completion).Outcome);
        Assert.AreEqual(amount, tally.Value);
        tally.Correct(7);
        published.Refresh();
        await Reaches(view.Reading, () => view.Value == 7);
    }

    [TestMethod]
    public async Task AModelKeepsItsBaseClassItsHistoryAndItsUndo()
    {
        const string NothingLeft = "Nothing of yours is left to undo.";
        var ledger = new Ledger();
        await using var host = new Host("generated/1");

        // The history needs to know who asks, which a marked operation is not told. So these two are added by hand to what
        // is generated.
        using var published = host.ExposeLedger("ledger", ledger, canRead: _ => true, canInvoke: (_, _) => false)
            .On("Add", Codecs.Int32, canInvoke: _ => true, (call, amount) =>
            {
                ledger.Add(call.Actor, amount);
                return Decision.Done;
            })
            .On("Undo", Codecs.Int32, canInvoke: who => who == "ada", (call, _) =>
                ledger.Undo(call.Actor) ? Decision.Done : Decision.Reject(NothingLeft));
        await using Session ada = await host.JoinLocalAsync("ada");
        await using Session ben = await JoinAsync(host, "ben");
        using LedgerProxy adas = ada.OpenLedger("ledger");
        using LedgerProxy bens = ben.OpenLedger("ledger");
        static Task<Receipt> Ask(Session who, string action, int argument = 0) =>
            who.Send("ledger", action, Codecs.Int32, argument).Completion;

        // Neither request says who sent it. The host knows, and the model keeps that.
        await Ask(ada, "Add", 1);
        await Ask(ben, "Add", 10);
        await Reaches(adas.Reading, () => adas.Total == 11);
        CollectionAssert.AreEqual(new[] { "ada", "ben" }, ledger.History);

        // Ben may not undo. Ada may, and only Ada's own step goes, although Ben's came later.
        Assert.AreEqual(Outcome.Rejected, (await Ask(ben, "Undo")).Outcome);
        Assert.AreEqual(Outcome.Applied, (await Ask(ada, "Undo")).Outcome);
        await Reaches(bens.Reading, () => bens.Total == 10);
        CollectionAssert.AreEqual(new[] { "ben" }, ledger.History);

        // What is left is Ben's. The model finds nothing to undo for Ada, says so and changes nothing.
        Receipt refused = await Ask(ada, "Undo");
        Assert.AreEqual((Outcome.Rejected, NothingLeft), (refused.Outcome, refused.Reason));
        Assert.AreEqual(10, ledger.Total);

        // The rest of the application still has the model it knew, and what is undone there reaches everyone too.
        Undoable model = ledger;
        Assert.IsTrue(model.Undo("ben"));
        published.Refresh();
        await Reaches(adas.Reading, () => adas.Total == 0);
        await Reaches(bens.Reading, () => bens.Total == 0);
    }

    [TestMethod]
    public void AnObservedModelIsFollowedUntilTheObservationEnds()
    {
        var lamp = new Lamp();
        var open = new Signal<bool>(true);
        bool mayTurn = true;
        Host host = null!;
        Scope component = null!;
        IDisposable observation = null!;
        Task<Session> joining = null!;

        // State belongs to the UI thread. A host made by the window's content works there; one made by the test itself
        // would read the lamp on any thread.
        using UITest ui = UITest.Mount(() =>
        {
            host = new Host("generated/1");
            Publication<bool> published = host.ExposeLamp("lamp", lamp, canRead: _ => true, canInvoke: (_, _) => mayTurn);
            joining = host.JoinLocalAsync("ada");
            return UI.Show(() => open.Value, () =>
            {
                component = Scope.CurrentScope!;
                observation = published.Observe();
                return UI.Text("");
            });
        });
        Session ada = ui.Await(joining);
        LampProxy seen = ada.OpenLamp("lamp");
        seen.Turn(true);
        ui.RunUntil(() => seen.Reading.Available && seen.IsOn);

        // The component that began the observation goes, and all that belongs to it. The observation does not.
        open.Value = false;
        ui.RunUntilIdle();
        Assert.IsTrue(component.IsDisposed);

        // No operation and no refresh: only the state changes.
        lamp.IsOn = false;
        Reactive.Flush();
        ui.RunUntil(() => !seen.IsOn);

        observation.Dispose();
        lamp.IsOn = true;
        Reactive.Flush();
        ui.RunUntilIdle();

        // What the change brought about has been sent by now, and the answer to a request comes after it. This request is
        // refused, since one that is carried out refreshes the lamp itself.
        mayTurn = false;
        Assert.AreEqual(Outcome.Rejected, ui.Await(seen.Turn(false).Completion).Outcome);
        Assert.IsFalse(seen.IsOn);

        ui.Await(ada.DisposeAsync().AsTask());
        ui.Await(host.DisposeAsync().AsTask());
    }

    [TestMethod]
    public async Task AHostWithoutAUIThreadDoesNotObserve()
    {
        await using var host = new Host("generated/1");
        using var published = host.ExposeLamp("lamp", new Lamp(), canRead: _ => true, canInvoke: (_, _) => true);

        // Nothing would tell the host of a change, so it refuses rather than stay silent.
        Assert.ThrowsExactly<InvalidOperationException>(() => published.Observe());
    }

    [TestMethod]
    public void AViewOfAnInterfaceIsThereWhileItCanBeRead()
    {
        var counter = new Counter();
        var seat = new Signal<CounterProxy?>(null);
        bool mayRead = false;
        Host host = null!;
        Publication<CounterSharing.Snapshot> published = null!;
        Task<Session> joining = null!;

        // It knows the interface only, and what it reads there throws while there is nothing to read.
        static Node View(ICounter counter) => UI.Text(() => $"{counter.Label}{counter.Value}").TestId("counter");

        using UITest ui = UITest.Mount(() =>
        {
            host = new Host("generated/1");
            published = host.ExposeCounter("counter", counter, canRead: _ => mayRead, canInvoke: (_, _) => true);
            joining = host.JoinLocalAsync("ada");
            return UI.Show(() => seat.Value is { Reading.Available: true },
                () => View(seat.Value!),
                () => UI.Text("nothing").TestId("counter"));
        });
        void Shows(string text) => ui.RunUntil(() => ((TextNode)ui.FindByTestId("counter")).Content == text);
        void Permit(bool read)
        {
            mayRead = read;
            published.Refresh();
        }

        // Before anyone has joined, and once Ada has but may not read it.
        Shows("nothing");
        Session ada = ui.Await(joining);
        seat.Value = ada.OpenCounter("counter");
        ui.RunUntilIdle();
        Shows("nothing");

        // The right to read comes, goes while the view is there, and comes back after a change.
        Permit(true);
        Shows("0");
        Permit(false);
        Shows("nothing");
        counter.Add(3);
        Permit(true);
        Shows("3");

        // Ada closes it and opens it again, and then the host closes it.
        seat.Value.Dispose();
        Shows("nothing");
        seat.Value = ada.OpenCounter("counter");
        Shows("3");
        published.Dispose();
        Shows("nothing");

        ui.Await(ada.DisposeAsync().AsTask());
        ui.Await(host.DisposeAsync().AsTask());
    }

    private static async Task<Session> JoinAsync(Host host, string participant)
    {
        (IConnection first, IConnection second) = Connections.Pair();
        Task accepting = host.AcceptAsync(first, participant);
        Session session = await Session.JoinAsync(second, "generated/1");
        await accepting;
        return session;
    }

    private static async Task Reaches<T>(Reading<T> reading, Func<bool> holds)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (reading.Available && holds())
                reached.TrySetResult();
        }

        reading.Changed += Check;
        Check();
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        reading.Changed -= Check;
    }

    private sealed class Counter : ICounter
    {
        public int Value { get; private set; }

        public string Label { get; private set; } = "";

        public void Add(int amount) => Value += amount;

        public void Rename(string label) => Label = label;

        public void Reset() => Value = 0;
    }
}
