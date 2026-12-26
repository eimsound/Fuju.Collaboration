using System.Runtime.CompilerServices;
using BoardSample;
using Fuju.Testing;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// The board sample's rules, reached as its applications reach them: Ada joins where the host runs, Ben over a
/// connection.
/// </summary>
[TestClass]
public sealed class BoardTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task APlaceObeysItsOwnerAloneAndGoesOnWhenTheyJoinAgain()
    {
        await using Host host = BoardModel.CreateHost();
        await using Session ada = await host.JoinLocalAsync("ada");
        Session ben = await JoinAsync(host, "ben");
        string adas = BoardModel.PlaceOf("ada"), bens = BoardModel.PlaceOf("ben");

        // Both press at the same time. The number is for both, and the place obeys only Ben.
        Task<Outcome>[] pressed =
        [
            Ask(ada, BoardModel.Count, BoardModel.Add), Ask(ben, BoardModel.Count, BoardModel.Add),
            Ask(ada, bens, BoardModel.Next), Ask(ben, bens, BoardModel.Next),
            Ask(ada, bens, BoardModel.Reset), Ask(ben, bens, BoardModel.Next),
            Ask(ada, adas, BoardModel.Next),
        ];
        CollectionAssert.AreEqual(
            new[]
            {
                Outcome.Applied, Outcome.Applied, Outcome.Rejected, Outcome.Applied, Outcome.Rejected, Outcome.Applied,
                Outcome.Applied,
            },
            await Task.WhenAll(pressed));
        using Reading<int> count = ada.Watch(BoardModel.Count, Codecs.Int32), hidden = ada.Watch(bens, Codecs.Int32);
        await Until(() => count.Value == 2);
        Assert.IsFalse(hidden.Available, "Ada is not even told that Ben has a place.");

        // Ben closes the window and opens it again.
        await ben.DisposeAsync();
        host.Forget("ben");
        await using Session again = await JoinAsync(host, "ben");
        using Reading<int> place = again.Watch(bens, Codecs.Int32), own = ada.Watch(adas, Codecs.Int32);
        Assert.AreEqual(2, place.Value);
        Assert.AreEqual(Outcome.Applied, await Ask(again, bens, BoardModel.Reset));
        await Until(() => place.Value == 0);
        Assert.AreEqual(1, own.Value);

        // Another application can send any number. The host takes only the step its buttons send.
        Assert.AreEqual(Outcome.Rejected, await Ask(again, bens, BoardModel.Next, step: 5));
        Assert.AreEqual(Outcome.Rejected, await Ask(again, BoardModel.Count, BoardModel.Add, step: -1));
        Assert.AreEqual((0, 2), (place.Value, count.Value));
    }

    [TestMethod]
    public async Task ATitleReplacesOnlyTheOneItWasMadeFrom()
    {
        await using Host host = BoardModel.CreateHost();
        await using Session ada = await host.JoinLocalAsync("ada"), ben = await JoinAsync(host, "ben");
        using Reading<string> adaSees = ada.Watch(BoardModel.Title, Codecs.String), benSees = ben.Watch(BoardModel.Title, Codecs.String);
        Assert.AreEqual("Our board", benSees.Value);
        long basis = benSees.Version;

        // Both write from the same title, and Ada's arrives first.
        Assert.AreEqual(Outcome.Applied, await Rename(ada, "Ada's board", basis));
        Assert.AreEqual(Outcome.Rejected, await Rename(ben, "Ben's board", basis));
        await Until(() => adaSees.Value == "Ada's board" && benSees.Value == "Ada's board");

        // Ben has seen it now, which does not make everything a title.
        Assert.AreEqual(Outcome.Rejected, await Rename(ben, " \n", benSees.Version));
        Assert.AreEqual(Outcome.Rejected, await Rename(ben, new string('x', BoardModel.MaxTitleLength + 1), benSees.Version));
        Assert.AreEqual(Outcome.Rejected, await Rename(ben, "Ben's board", 0));
        Assert.AreEqual("Ada's board", adaSees.Value);
        Assert.AreEqual(Outcome.Applied, await Rename(ben, "Ben's board", benSees.Version));
        await Until(() => adaSees.Value == "Ben's board");
    }

    [TestMethod]
    public void InTheWindowADraftSurvivesSomeoneElsesTitleAndEveryPressCounts()
    {
        Host host = null!;
        Task<Session[]> joining = null!;

        // Ben's window. What Ada does arrives from elsewhere.
        using UITest ui = UITest.Mount(() =>
        {
            host = BoardModel.CreateHost();
            joining = Task.WhenAll(host.JoinLocalAsync("ada"), host.JoinLocalAsync("ben"));
            return Await(_ => joining, loading: () => Text("Joining"), error: e => Text(e.Message),
                content: joined => new BoardView(joined[1], new Participants("ben", "Ben")));
        }, new Size(520, 640));
        Session ada = ui.Await(joining)[0], ben = joining.Result[1];
        using Reading<string> title = ada.Watch(BoardModel.Title, Codecs.String);
        ui.RunUntil(() => Shows("board-title", "Our board"));

        ui.Fill("title", "Ben's board");
        Assert.AreEqual(Outcome.Applied, ui.Await(Rename(ada, "Ada's board", title.Version)));
        ui.RunUntil(() => Shows("board-title", "Ada's board"));
        ui.Expect("title").HasText("Ben's board");
        ui.Expect("save").IsDisabled();
        ui.Click("keep");
        ui.Click("save");
        ui.RunUntil(() => title.Value == "Ben's board");

        // Ada can press the number they share, and not Ben's position.
        Task<Outcome> refused = Ask(ada, BoardModel.PlaceOf("ben"), BoardModel.Next);
        Task<Outcome> added = Ask(ada, BoardModel.Count, BoardModel.Add);
        ui.Click("next");
        ui.Click("next");
        ui.Click("add");
        Assert.AreEqual((Outcome.Rejected, Outcome.Applied), (ui.Await(refused), ui.Await(added)));
        ui.RunUntil(() => Shows("count", "2") && Shows("position", "2"));

        ui.Await(ada.DisposeAsync().AsTask());
        ui.Await(ben.DisposeAsync().AsTask());
        ui.Await(host.DisposeAsync().AsTask());

        bool Shows(string text, string content) =>
            ui.TryFind(node => node.TestIdentifier == text) is TextNode shown && shown.Content == content;
    }

    [TestMethod]
    public void WhatBenIsTypingOutlivesTheSessionAndDoesNotReplaceATitleHeHasNotSeen()
    {
        using var ben = new BensWindow(BoardModel.CreateHost);
        UITest ui = ben.Ui;
        Session ada = ui.Await(ben.Host.JoinLocalAsync("ada"));
        using Reading<string> title = ada.Watch(BoardModel.Title, Codecs.String);

        // The connection goes in the middle of a letter that takes an input method two keys, and comes back.
        ui.Fill("title", "Ben's caf");
        ui.Window.CompositionStart();
        ui.Window.CompositionUpdate("\u00b4", 1, 0);
        ben.LoseConnection();
        ben.Return();
        ui.Window.Type("\u00e9");
        ui.Window.CompositionEnd();
        ui.Expect("title").HasText("Ben's caf\u00e9").IsFocused();
        ui.Expect("save").IsEnabled();

        // He presses twice before the first answer can be there. A title that was sent without him would be there first.
        Point add = UITest.CenterOf(ui.FindByTestId("add"));
        ui.Window.Click(add);
        ui.Window.Click(add);
        ben.WaitFor("count", "2");
        ui.Expect("board-title").HasText("Our board");

        // Without a connection he does not see what Ada does. With the next one he does, and his own is still there.
        ben.LoseConnection();
        Assert.AreEqual(Outcome.Applied, ui.Await(Rename(ada, "Ada's board", title.Version)));
        ben.Return();
        ben.WaitFor("title-note", "Someone changed the title to \u201cAda's board\u201d. Yours is not saved.");
        ui.Expect("title").HasText("Ben's caf\u00e9").IsFocused();
        ui.Expect("save").IsDisabled();
        ui.Click("keep");
        ui.Click("save");
        ben.WaitFor("board-title", "Ben's caf\u00e9");
        ben.WaitFor("title-note", "Everyone sees the title.");

        ui.Await(ada.DisposeAsync().AsTask());
    }

    [TestMethod]
    public void ARightTakenBackTakesTheDraftAndAPressWithoutSuccessIsShown()
    {
        // The sample's host lets everybody read the title and refuses no press a person gets to make.
        bool mayRead = true;
        using var ben = new BensWindow(() =>
        {
            var host = new Host(BoardModel.Contract);
            host.Expose(BoardModel.Title, Codecs.String, () => "Our board", _ => mayRead);
            host.Expose(BoardModel.Count, Codecs.Int32, () => 0, _ => true)
                .On(BoardModel.Add, Codecs.Int32, _ => true, (_, _) => Decision.Reject("That is enough."));
            return host;
        });
        UITest ui = ben.Ui;
        ui.Click("add");
        ben.WaitFor("problem", "\u201cAdd 1\u201d was not done. That is enough.");

        // The answer to this press is lost with the connection, and while there is none Ada takes the title back.
        ui.Fill("title", "Ben's board");
        ui.Window.Click(UITest.CenterOf(ui.FindByTestId("add")));
        ben.LoseConnection();
        ui.Expect("title").HasText("Ben's board");
        mayRead = false;
        ben.Return();
        ben.WaitFor("problem", "The connection was lost before the answer. Look at the numbers before you press again.");
        ui.Expect("title").HasText("").IsDisabled();

        // What Ben may see again is the board's title, and not what he had made of it. The same without a new session.
        Allow(true);
        ui.Fill("title", "Ben's board");
        Allow(false);
        Allow(true);

        void Allow(bool allowed)
        {
            mayRead = allowed;
            ben.Host.Refresh();
            ben.WaitFor("board-title", allowed ? "Our board" : "\u2013");
            ui.Expect("title").HasText(allowed ? "Our board" : "");
        }
    }

    /// <summary>
    /// The window of Ben's application, with a host in the place of Ada's and connections in memory. He returns under his
    /// name, in a new session, when a test says so.
    /// </summary>
    private sealed class BensWindow : IDisposable
    {
        private IConnection? _connection;
        private volatile bool _forgotten;

        public BensWindow(Func<Host> createHost)
        {
            Host host = null!;
            Ui = UITest.Mount(clock =>
            {
                host = createHost();
                host.Disconnected += participant =>
                {
                    host.Forget(participant);
                    if (participant == "ben")
                        _forgotten = true;
                };
                return new GuestDesk(ConnectAsync, clock);
            }, new Size(520, 640));
            Host = host;
            WaitFor("board-title", "Our board");

            Task<IConnection> ConnectAsync(CancellationToken closed)
            {
                (IConnection hostEnd, IConnection guestEnd) = Connections.Pair();
                _ = host.AcceptAsync(hostEnd, "ben", closed);
                _connection = guestEnd;
                return Task.FromResult(guestEnd);
            }
        }

        public UITest Ui { get; }

        public Host Host { get; }

        public void LoseConnection()
        {
            _forgotten = false;
            Ui.Await(_connection!.DisposeAsync().AsTask());
            WaitFor("offline", "Not connected");
            // Both ends must see the disconnect before Ben can rejoin under the same name.
            Ui.RunUntil(() => _forgotten && Ui.Time.ActiveTimers > 0);
        }

        /// <summary>Lets the window find the board again, and waits until it shows the new session.</summary>
        public void Return()
        {
            Ui.AdvanceTime(LocalLink.RetryDelay);
            Ui.RunUntil(() => Ui.TryFind(static node => node.TestIdentifier == "offline") is null);
        }

        public void WaitFor(string text, string content) =>
            Ui.RunUntil(() => Ui.TryFind(node => node.TestIdentifier == text) is TextNode shown && shown.Content == content);

        public void Dispose()
        {
            Ui.Await(Host.DisposeAsync().AsTask());
            Ui.Dispose();
        }
    }

    private static async Task<Session> JoinAsync(Host host, string person)
    {
        (IConnection hostEnd, IConnection guestEnd) = Connections.Pair();
        Task accepting = host.AcceptAsync(hostEnd, person);
        Session session = await Session.JoinAsync(guestEnd, BoardModel.Contract);
        await accepting;
        return session;
    }

    private static Task<Outcome> Ask(Session session, string target, string action, int step = 1) =>
        OutcomeOf(session.Send(target, action, Codecs.Int32, step));

    private static Task<Outcome> Rename(Session session, string text, long basisVersion) =>
        OutcomeOf(BoardModel.Rename(session, text, basisVersion));

    private static async Task<Outcome> OutcomeOf(Request request) => (await request.Completion.WaitAsync(Patience)).Outcome;

    // An answer and the reading that shows its result arrive in either order.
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
}
