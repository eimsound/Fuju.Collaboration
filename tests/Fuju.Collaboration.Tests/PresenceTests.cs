using System.Diagnostics;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// Participants and direct following, without a session or a window on a screen. Updates and page loads wait until a test
/// lets them through, so every order here is a chosen one.
/// </summary>
[TestClass]
public sealed class PresenceTests
{
    [TestMethod]
    public void AnApplicationDrivesEverybodyWithoutALink()
    {
        var people = new Participants("ada", "Ada");
        Participant helper = people.Add("helper", "Helper", isAgent: true);
        SharedWindow window = people.OpenWindow();
        SharedArea list = window.Share("list");
        var seen = new List<FollowStatus>();
        using Effect effect = Effect.Start(() => seen.Add(window.FollowStatus));

        // An agent that only points at what it works on shows no view to follow.
        helper.Active = new Place("list", "count");
        window.Follow(helper);
        Reactive.Flush();
        Assert.IsNull(list.Goal);
        Assert.AreEqual("ada", helper.Followers.Single().Id);

        AreaView item = AreaView.AtItem("list", "count", 0, 0.25);
        helper.View = new SharedView(null, item);
        Reactive.Flush();
        Assert.AreEqual(item, list.Goal);

        people.Remove(helper);
        Reactive.Flush();
        Assert.IsNull(list.Goal);
        Assert.IsNull(helper.Active, "Whoever still holds on to them shows nothing of them either.");
        CollectionAssert.AreEqual(
            new[] { FollowStatus.None, FollowStatus.Unavailable, FollowStatus.Following, FollowStatus.None }, seen);
    }

    [TestMethod]
    public void AFollowerGetsTheWholeViewByContentAndNobodyElseAny()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob"), eve = room.Join("eve");
        SharedArea canvas = ada.Window.Share("canvas"), notes = ada.Window.Share("notes");
        ada.Area.View = AreaView.AtItem("list", "count", 0, 0.5);
        canvas.View = AreaView.Region("canvas", -10, 20, 300, 200);
        notes.View = AreaView.Scrolled("notes", 0, 1);
        room.Deliver();
        Assert.AreEqual(ViewState.Unknown, room.Host.Find("ada")!.View.State);

        bob.Follow(ada);
        room.Deliver();
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
        Assert.AreEqual(ada.Area.View, bob.Area.Goal);
        Assert.AreEqual(canvas.View, bob.Window.Share("canvas").Goal);
        Assert.AreEqual(notes.View, bob.Window.Share("notes").Goal);
        Assert.AreEqual("bob", ada.People.Local!.Followers.Single().Id);
        Assert.AreEqual(ViewState.Unknown, eve.Find(ada).View.State);

        bob.Window.StopFollowing();
        room.Deliver();
        ada.Area.View = AreaView.AtItem("list", "other");
        room.Deliver();
        Assert.AreEqual(ViewState.Unknown, room.Host.Find("ada")!.View.State);
        Assert.AreEqual(0, ada.People.Local!.Followers.Count);
    }

    [TestMethod]
    public void EachWindowFollowsOnItsOwnUntilItsPersonActsThere()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob"), eve = room.Join("eve");
        SharedArea popupOrigin = bob.OpenSecondWindow();
        SharedWindow second = popupOrigin.Window;
        bob.Follow(ada);
        second.Follow(bob.Find(eve));
        room.Deliver();
        Assert.AreEqual(FollowStatus.Following, second.FollowStatus);

        // The pointer, scrolling by the program and what happens elsewhere in the window are not the person taking over.
        popupOrigin.Pointer = new Place("list", "count", 0.5, 0.5);
        popupOrigin.View = AreaView.AtItem("list", "count");
        second.IsBusy = true;
        second.IsBusy = false;
        Assert.AreEqual(FollowStatus.Following, second.FollowStatus);

        // A popup outlives the area it was opened from, and still counts as the area.
        popupOrigin.Dispose();
        popupOrigin.Operated();
        room.Deliver();
        Assert.AreEqual(FollowStatus.None, second.FollowStatus);
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
        Assert.AreEqual(0, eve.People.Local!.Followers.Count);

        bob.Window.SetPage("elsewhere"); // Their own way to another page.
        Assert.AreEqual(FollowStatus.None, bob.Window.FollowStatus);

        // The page a window starts out on is nobody's way anywhere.
        SharedWindow third = bob.People.OpenWindow();
        third.Follow(bob.Find(ada));
        third.SetPage("start");
        Assert.AreSame(bob.Find(ada), third.Following);
    }

    [TestMethod]
    public void AWindowTheApplicationChoseOrTheLastOneUsedIsFollowed()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        SharedArea secondArea = ada.OpenSecondWindow();
        secondArea.View = AreaView.AtItem("list", "second");
        ada.Area.View = AreaView.AtItem("list", "first");
        bob.Follow(ada);
        room.Deliver();
        Assert.AreEqual("first", bob.Area.Goal?.Item);

        secondArea.Operated();
        room.Deliver();
        Assert.AreEqual("second", bob.Area.Goal?.Item);

        ada.People.PublicWindow = ada.Window;
        room.Deliver();
        Assert.AreEqual("first", bob.Area.Goal?.Item);

        ada.Window.Dispose();
        room.Deliver();
        Assert.AreEqual("second", bob.Area.Goal?.Item);
    }

    [TestMethod]
    public void AFollowedViewIsNotPassedOn()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob"), eve = room.Join("eve");
        bob.Follow(ada);
        eve.Follow(bob);
        room.Deliver();
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
        Assert.AreEqual(FollowStatus.FollowingOthers, eve.Window.FollowStatus);
        Assert.IsNull(eve.Area.Goal);

        bob.Area.View = AreaView.AtItem("list", "count");
        bob.Area.Operated();
        room.Deliver();
        Assert.AreEqual("count", eve.Area.Goal?.Item);
    }

    [TestMethod]
    public void APrivatePageTakesDownWhatWasShownAndSaysNothingMore()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        bob.Follow(ada);
        ada.ShowEverything("count");
        room.Deliver();
        Participant shown = bob.Find(ada);
        Assert.AreEqual(new Place("list", "count", 0.5, 0.5) { Page = "home" }, shown.Pointer);
        Assert.AreEqual(1, shown.Selection.Count);

        // Another window of hers is not shown in its place: that would give the change away.
        ada.OpenSecondWindow().View = AreaView.AtItem("list", "count");
        ada.Window.SetPage("secret", isPrivate: true);
        room.Deliver();
        Assert.IsNull(shown.Pointer);
        Assert.IsNull(shown.Active);
        Assert.AreEqual(0, shown.Selection.Count);
        Assert.AreEqual(SharedView.None, shown.View);
        Assert.AreEqual(FollowStatus.Unavailable, bob.Window.FollowStatus);
        Assert.AreEqual("home", bob.Window.Page);

        ada.ShowEverything("diary");
        Assert.IsFalse(ada.Up.TryTake(out _), "Even the number of moves is private.");

        // Nothing open is a page like any other, and not private. What she did on the private page stays there.
        ada.Window.SetPage(null);
        room.Deliver();
        Assert.IsNull(shown.Pointer);
        Assert.IsNull(shown.Active);
        Assert.AreEqual(0, shown.Selection.Count);
        Assert.AreEqual(ViewState.Shown, shown.View.State);
        Assert.AreEqual(0, shown.View.Areas.Count);
        Assert.AreEqual(1, bob.Loads.Count);
        Assert.IsNull(bob.Loads[0].Page);
        bob.Loads[0].Finish();
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
    }

    [TestMethod]
    [DataRow("home", "home")]
    [DataRow(null, null)]
    [DataRow("diary", "home")]
    public void WhatWasSetOnAPrivatePageIsNotToldOnceTheWindowIsPublic(string? hidden, string? page)
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        ada.Window.SetPage(hidden, isPrivate: true);
        ada.ShowEverything("secret");
        ada.Window.SetPage(page);
        room.Deliver();
        AssertBobSees(null);

        // What she does there from now on is told, and saying again which page it is takes nothing away.
        ada.ShowEverything("count");
        ada.Window.SetPage(page);
        room.Deliver();
        AssertBobSees("count");

        void AssertBobSees(string? item)
        {
            Participant shown = bob.Find(ada);
            Assert.AreEqual(item, shown.Pointer?.Item);
            Assert.AreEqual(item, shown.Active?.Item);
            Assert.AreEqual(item, shown.Selection.SingleOrDefault().Item);
        }
    }

    [TestMethod]
    public void AnAreaOfThePageBeforeSaysNothingOnTheNextOne()
    {
        // Until the next layout the interface of the page before is still there, and may still say what is selected in it.
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        Participant shown = bob.Find(ada);
        ada.Window.SetPage("diary", isPrivate: true);
        ada.Window.SetPage("home");
        ada.Area.Selection = [new SharedSelection("list", "secret")];
        ada.Area.Active = "secret";
        ada.Area.Pointer = new Place("list", "secret");
        room.Deliver();
        Assert.AreEqual(0, shown.Selection.Count);
        Assert.IsNull(shown.Active);
        Assert.IsNull(shown.Pointer);

        // The interface of the next page shares its own.
        SharedArea next = ada.Window.Share("list");
        next.Selection = [new SharedSelection("list", "count")];
        room.Deliver();
        Assert.AreEqual("count", shown.Selection.Single().Item);

        // One that is on both pages says so by what it shows of it. Then what was set since is told, and nothing older.
        next.Active = "count";
        ada.Window.SetPage("report");
        next.Selection = [new SharedSelection("list", "other")];
        room.Deliver();
        Assert.AreEqual(0, shown.Selection.Count);
        next.View = null;
        room.Deliver();
        Assert.AreEqual(new SharedSelection("list", "other") { Page = "report" }, shown.Selection.Single());
        Assert.IsNull(shown.Active);
    }

    [TestMethod]
    public void EachRecipientGetsOnlyWhatTheyMaySee()
    {
        // The answer for a page holds for everything on it, whatever is said about an item there.
        Exception? failure = null;
        var room = new Room((who, place) => who != "bob" || (failure is not null ? throw failure
            : place.Area is null ? place.Page != "archive" : place.Item != "hidden"));
        Device ada = room.Join("ada"), bob = room.Join("bob"), eve = room.Join("eve");
        bob.Follow(ada);
        eve.Follow(ada);
        ada.ShowEverything("hidden");
        ada.Area.Selection = [new SharedSelection("list", "hidden"), new SharedSelection("list", "count", 2, 2)];
        SharedArea notes = ada.Window.Share("notes");
        notes.View = AreaView.Scrolled("notes", 0, 0.5);
        room.Deliver();
        Participant forBob = bob.Find(ada), forEve = eve.Find(ada);
        Assert.IsNull(forBob.Pointer);
        Assert.IsNull(forBob.Active);
        Assert.AreEqual("count", forBob.Selection.Single().Item);
        Assert.IsNull(bob.Area.Goal);
        Assert.AreEqual("notes", forBob.View.Areas.Single().Area);
        Assert.AreEqual("hidden", forEve.Pointer?.Item);
        Assert.AreEqual(2, forEve.Selection.Count);
        Assert.AreEqual("hidden", eve.Area.Goal?.Item);

        // Of a page they may not see they learn neither its name nor the items on it, nor why she cannot be followed.
        ada.Window.SetPage("archive");
        ada.ShowEverything("count");
        room.Deliver();
        Assert.AreEqual(SharedView.None, forBob.View);
        Assert.IsNull(forBob.Pointer);
        Assert.AreEqual(0, forBob.Selection.Count);
        Assert.AreEqual("archive", forEve.View.Page);

        // Back where he may be he sees all of it again.
        ada.Window.SetPage("home");
        ada.ShowEverything("count");
        room.Deliver();
        AssertBobSees("count");

        // An answer that fails is a refusal, for him alone: what he was shown goes, and comes back with the answers. The
        // trace gets the type of the failure and none of its words, and a listener that fails itself changes nothing.
        failure = new InvalidDataException("bob count home");
        var listener = new FailingListener();
        Trace.Listeners.Add(listener);
        try
        {
            room.Host.Refresh();
            room.Deliver();
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        AssertBobSees(null);
        Assert.AreEqual(SharedView.None, forBob.View);
        Assert.AreEqual(FollowStatus.Unavailable, bob.Window.FollowStatus);
        Assert.AreEqual("count", forEve.Pointer?.Item);
        Assert.IsTrue(listener.Lines.Count > 0);
        foreach (string line in listener.Lines)
        {
            Assert.IsTrue(line.Contains(nameof(InvalidDataException)), line);
            Assert.IsFalse(line.Contains("bob") || line.Contains("count") || line.Contains("home"), line);
        }

        failure = null;
        room.Host.Refresh();
        room.Deliver();
        AssertBobSees("count");

        void AssertBobSees(string? item)
        {
            Assert.AreEqual(item, forBob.Pointer?.Item);
            Assert.AreEqual(item, forBob.Active?.Item);
            Assert.AreEqual(item, forBob.Selection.SingleOrDefault().Item);
            Assert.AreEqual(item, bob.Area.Goal?.Item);
        }
    }

    [TestMethod]
    public void OnlyTheNewestPageOpensAndOnlyWhileStillFollowing()
    {
        Action<Room, Device, Device>[] endings =
        [
            (_, _, bob) => bob.Window.StopFollowing(),
            (_, _, bob) => bob.Area.Operated(),
            (_, _, bob) => bob.Window.SetPage("elsewhere"),
            (_, _, bob) => bob.Window.Dispose(),
            (room, _, bob) => bob.Window.Follow(bob.People.Find("eve")!),
            (room, ada, _) => { ada.Window.SetPage("settings", isPrivate: true); room.Deliver(); },
            (room, _, bob) => room.Disconnect(bob),
            (room, ada, _) => { ada.Window.SetPage("home"); room.Deliver(); },
        ];
        foreach (Action<Room, Device, Device> end in endings)
        {
            var room = new Room();
            Device ada = room.Join("ada"), bob = room.Join("bob");
            room.Join("eve");
            bob.Follow(ada);
            ada.Window.SetPage("report");
            room.Deliver();
            Assert.AreEqual(FollowStatus.Opening, bob.Window.FollowStatus);
            end(room, ada, bob);
            Assert.IsTrue(bob.Loads[0].Token.IsCancellationRequested);
            bob.Loads[0].Finish();
            Assert.AreEqual(0, bob.Shown.Count);
        }

        // Following again is a new attempt. She passes through one page to the next, and they finish in the other order.
        var again = new Room();
        Device ann = again.Join("ada"), ben = again.Join("bob");
        ben.Follow(ann);
        ann.Window.SetPage("report");
        again.Deliver();
        ben.Follow(ann);
        again.Deliver();
        ben.Loads[0].Finish();
        Assert.AreEqual(0, ben.Shown.Count);
        ann.Window.SetPage("budget");
        again.Deliver();
        ben.Loads[2].Finish();
        ben.Loads[1].Finish();
        CollectionAssert.AreEqual(new[] { "budget" }, ben.Shown);
        Assert.AreEqual("budget", ben.Window.Page);
        Assert.IsFalse(ben.Loads[2].Token.IsCancellationRequested, "The page that is shown may still be using it.");

        // Where the window cannot go it stays, and does not keep trying.
        ann.Window.SetPage("gone");
        again.Deliver();
        ben.Loads[3].Refuse();
        ann.Area.View = AreaView.AtItem("list", "count");
        again.Deliver();
        Assert.AreEqual(FollowStatus.Unavailable, ben.Window.FollowStatus);
        Assert.AreEqual(4, ben.Loads.Count);
        Assert.AreEqual("budget", ben.Window.Page);

        // The application may take them somewhere else instead.
        ben.Window.OpenPage = (_, _) => Task.FromResult<Action?>(() => ben.Window.SetPage("sign-in"));
        ann.Window.SetPage("report");
        again.Deliver();
        Assert.AreEqual("sign-in", ben.Window.Page);
        Assert.AreEqual(FollowStatus.None, ben.Window.FollowStatus);
    }

    [TestMethod]
    public void APageChangeWaitsForInputInProgress()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        bob.Follow(ada);
        ada.Window.SetPage("report");
        room.Deliver();
        bob.Window.IsBusy = true; // Composing in the chat, outside every shared area, since before the page was ready.
        bob.Loads[0].Finish();
        Assert.AreEqual(FollowStatus.Opening, bob.Window.FollowStatus);
        Assert.AreEqual(0, bob.Shown.Count);

        // Straight to where she is by then.
        ada.Window.SetPage("budget");
        room.Deliver();
        bob.Loads[1].Finish();
        bob.Window.IsBusy = false;
        CollectionAssert.AreEqual(new[] { "budget" }, bob.Shown);
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);

        // The interface reports the page it was taken to a frame later. That is not the person's own choice.
        bob.Window.SetPage("budget");
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
    }

    [TestMethod]
    public void OnceFollowingHasReachedAPageTheFirstReportCanBeTheirOwnChoice()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");

        // The application follows before it has said where its windows start out, so the model says where they got to.
        SharedWindow first = Follow(), second = Follow();
        Assert.AreEqual("home", first.Page);
        first.SetPage("home"); // The application's own report of it, a frame later.
        first.OpenPage = (page, _) => Task.FromResult<Action?>(() => first.SetPage(page)); // The next one comes at once.
        second.SetPage("notes"); // The person went on from there by themselves.

        ada.Window.SetPage("report");
        room.Deliver();
        Assert.AreEqual("report", first.Page);
        Assert.AreEqual(FollowStatus.Following, first.FollowStatus);
        Assert.AreEqual("notes", second.Page);
        Assert.IsNull(second.Following);

        // The same where the window was there already: both had nothing open.
        ada.Window.SetPage(null);
        room.Deliver();
        SharedWindow third = Follow();
        third.SetPage("notes");
        Assert.IsNull(third.Following);

        SharedWindow Follow()
        {
            SharedWindow window = bob.People.OpenWindow();
            window.OpenPage = (_, _) => Task.FromResult<Action?>(() => { });
            window.Follow(bob.Find(ada));
            room.Deliver();
            Assert.AreEqual(FollowStatus.Following, window.FollowStatus);
            return window;
        }
    }

    [TestMethod]
    public void AWithdrawnRightVoidsTheLoadEvenIfItIsBackBeforeAnybodyHeard()
    {
        bool allowed = true;
        var room = new Room((who, place) => allowed || who != "bob" || place.Page != "report");
        Device ada = room.Join("ada"), bob = room.Join("bob");
        bob.Follow(ada);
        ada.Window.SetPage("report");
        room.Deliver();

        allowed = false;
        room.Host.Refresh();
        allowed = true;
        room.Host.Refresh();
        room.Deliver();
        bob.Loads[0].Finish();
        Assert.AreEqual(0, bob.Shown.Count, "It was read under the right that was withdrawn.");
        bob.Loads[1].Finish();
        CollectionAssert.AreEqual(new[] { "report" }, bob.Shown);

        // The same if she was elsewhere meanwhile, and the connection carried only the last of it.
        bob.Window.SetPage("home");
        bob.Follow(ada);
        room.Deliver();
        ada.Window.SetPage("notes");
        ada.Send();
        while (bob.Down.TryTake(out _))
        {
        }

        allowed = false;
        room.Host.Refresh();
        allowed = true;
        room.Host.Refresh();
        ada.Window.SetPage("report");
        room.Deliver();
        bob.Loads[2].Finish();
        Assert.AreEqual(1, bob.Shown.Count);
        bob.Loads[3].Finish();
        Assert.AreEqual(2, bob.Shown.Count);

        allowed = false;
        room.Host.Refresh();
        room.Deliver();
        Assert.AreEqual(FollowStatus.Unavailable, bob.Window.FollowStatus);
        Assert.AreEqual(ViewState.None, bob.Find(ada).View.State);
    }

    [TestMethod]
    public void ALostConnectionTakesDownWhatWasOnlyTrueThenAndStartsOver()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        room.Join("eve");
        bob.Follow(ada);
        ada.ShowEverything("count");
        room.Deliver();
        Participant shown = bob.Find(ada);
        ada.Area.Pointer = new Place("list", "late");
        Assert.IsTrue(ada.Up.TryTake(out PresenceUpdate late));
        PresenceLink old = ada.Down;

        room.Disconnect(ada);
        room.Deliver();
        Assert.IsFalse(shown.IsConnected);
        Assert.IsNull(shown.Pointer);
        Assert.AreEqual(FollowStatus.Disconnected, bob.Window.FollowStatus);
        Assert.IsFalse(old.Receive(late), "The connection it came on has been replaced.");

        room.Connect(ada);
        room.Deliver();
        Assert.IsTrue(shown.IsConnected);
        Assert.AreEqual("late", shown.Pointer?.Item);
        Assert.AreEqual("count", bob.Area.Goal?.Item);

        // While Bob is away himself he shows nobody as present. Who left meanwhile is gone when he is back.
        room.Disconnect(bob);
        Assert.IsFalse(shown.IsConnected);
        Assert.AreEqual(3, bob.People.All.Count);
        room.Host.Remove(room.Host.Find("eve")!);
        room.Connect(bob);
        room.Deliver();
        Assert.IsNull(bob.People.Find("eve"));
        Assert.IsNull(ada.People.Find("eve"));
        Assert.AreEqual(FollowStatus.Following, bob.Window.FollowStatus);
    }

    [TestMethod]
    public void AnOldUpdateNeitherReplacesANewerOneNorBringsSomeoneBack()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        ada.Area.Pointer = new Place("list", "old");
        ada.Send();
        PresenceUpdate old = bob.TakeDown(PresencePart.Pointer);
        ada.Area.Pointer = new Place("list", "new");
        ada.Send();
        PresenceUpdate current = bob.TakeDown(PresencePart.Pointer);
        Assert.IsTrue(bob.Up.Receive(current));
        Assert.IsFalse(bob.Up.Receive(old));
        Assert.AreEqual("new", bob.Find(ada).Pointer?.Item);

        ada.Area.Pointer = null;
        ada.Send();
        old = bob.TakeDown(PresencePart.Pointer);
        room.Host.Remove(room.Host.Find("ada")!);
        room.Deliver();
        Assert.IsFalse(bob.Up.Receive(old));
        Assert.IsNull(bob.People.Find("ada"));
    }

    [TestMethod]
    public void WhoComesBackShowsNothingOfBeforeEvenIfNobodyHeardTheyLeft()
    {
        var room = new Room();
        Device bob = room.Join("bob");
        Participant helper = room.Host.Add("helper", "Helper");
        helper.Pointer = new Place("list", "count");
        helper.Selection = [new SharedSelection("list", "count")];
        helper.View = new SharedView("home", AreaView.AtItem("list", "count"));
        room.Deliver();
        Participant before = bob.People.Find("helper")!;
        bob.Window.Follow(before);
        room.Deliver();
        Assert.AreEqual(("count", "count", "count"), (before.Pointer?.Item, before.Selection.Single().Item, bob.Area.Goal?.Item));

        room.Host.Remove(helper);
        Assert.IsTrue(bob.Down.TryTake(out PresenceUpdate left) && left.HasLeft);
        room.Host.Add("helper", "Helper"); // The next update of the same part takes the place of that one, which is never sent.
        room.Deliver();
        Participant shown = bob.People.Find("helper")!;
        Assert.IsNull(shown.Pointer);
        Assert.AreEqual(0, shown.Selection.Count);
        Assert.IsNull(bob.Area.Goal);
    }

    [TestMethod]
    public void AnEffectThatReportsDoesNotDependOnWhatTheModelReads()
    {
        var people = new Participants("ada", "Ada");
        Participant helper = people.Add("helper", "Helper");
        SharedWindow window = people.OpenWindow();
        SharedArea list = window.Share("list");
        var pages = new StateList<string>(["home"]);
        int runs = 0;
        using Effect effect = Effect.Start(() =>
        {
            runs++;
            window.SetPage(pages[^1]);
            list.View = AreaView.AtItem("list", pages[^1]);
        });
        helper.View = new SharedView("next");
        window.Follow(helper);
        pages.Add("next");
        Reactive.Flush();
        Assert.AreEqual(2, runs);
        Assert.AreEqual(FollowStatus.Following, window.FollowStatus);

        helper.View = new SharedView("next", AreaView.AtItem("list", "count"));
        helper.IsConnected = false;
        people.Add("late", "Late");
        Reactive.Flush();
        Assert.AreEqual(2, runs);
    }

    [TestMethod]
    public void AParticipantSpeaksForNobodyElseAndNotForTheirOwnName()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob");
        var forged = new PresenceUpdate { Participant = "bob", Part = PresencePart.Pointer, Version = 100, Pointer = new Place("list") };
        Assert.IsFalse(ada.Down.Receive(forged));
        Assert.IsTrue(ada.Down.Receive(new PresenceUpdate { Participant = "ada", Version = 100, Name = "Bob", HasLeft = true, Status = "Here" }));
        Assert.IsFalse(ada.Down.Receive(forged with { Participant = "ada", Pointer = new Place("list", "count", double.NaN, 0) }));
        Assert.IsFalse(ada.Down.Receive(new PresenceUpdate
        {
            Participant = "ada",
            Part = PresencePart.Selection,
            Version = 100,
            Selection = [new SharedSelection("list", "count", -7, 3)],
        }));
        room.Deliver();
        Assert.AreEqual("Ada", bob.Find(ada).Name);
        Assert.AreEqual("Here", bob.Find(ada).Status);
        Assert.IsNull(bob.Find(ada).Pointer);
        Assert.IsFalse(bob.Up.Receive(forged), "Nobody else says where the person at this device is.");
    }

    [TestMethod]
    public void OnlyTheNewestStateIsTakenAndReadyIsRaisedOnceUntilThen()
    {
        var room = new Room();
        Device ada = room.Join("ada"), bob = room.Join("bob"), eve = room.Join("eve");
        int ready = 0;
        bob.Down.Ready += () => ready++;
        for (int i = 0; i < 5; i++)
        {
            ada.Area.Pointer = new Place("list", "count", i / 10.0, 0);
            ada.Send();
        }

        Assert.AreEqual(1, ready);
        Assert.IsTrue(bob.Down.TryTake(out PresenceUpdate update));
        Assert.AreEqual(0.4, update.Pointer?.X);
        Assert.IsFalse(bob.Down.TryTake(out _));
        ada.Area.Selection = [new SharedSelection("list", "count")];
        ada.Send();
        Assert.AreEqual(2, ready);

        // A connection that takes one at a time still gets round to everything while one pointer never rests.
        eve.Area.Selection = [new SharedSelection("list", "count")];
        eve.Send();
        List<string> waiting = ["ada", "eve"];
        for (int i = 0; i < 8 && waiting.Count > 0; i++)
        {
            ada.Area.Pointer = new Place("list", "count", 0, i / 10.0);
            ada.Send();
            if (bob.Down.TryTake(out update) && update.Part == PresencePart.Selection)
                waiting.Remove(update.Participant);
        }

        Assert.AreEqual(0, waiting.Count);
    }

    /// <summary>A host without a window, and a device for everyone who joined.</summary>
    private sealed class Room(Func<string, Place, bool>? canSee = null)
    {
        private readonly List<Device> _devices = [];

        public Participants Host { get; } = new(canSee);

        public Device Join(string id)
        {
            Host.Add(id, char.ToUpperInvariant(id[0]) + id[1..]);
            var device = new Device(id);
            _devices.Add(device);
            Connect(device);
            Deliver();
            return device;
        }

        public void Connect(Device device)
        {
            device.Down = Host.ConnectTo(Host.Find(device.Id)!);
            device.Up = device.People.ConnectToHost();
        }

        public void Disconnect(Device device)
        {
            device.Down.Dispose();
            device.Up.Dispose();
        }

        /// <summary>Carries updates both ways until nobody has any left.</summary>
        public void Deliver()
        {
            bool any;
            do
            {
                any = false;
                foreach (Device device in _devices)
                {
                    any |= device.Send();
                    while (device.Down.TryTake(out PresenceUpdate update))
                    {
                        device.Up.Receive(update);
                        any = true;
                    }
                }
            }
            while (any);
        }
    }

    /// <summary>One person's application with one window on the page "home", sharing the area "list".</summary>
    private sealed class Device
    {
        public Device(string id)
        {
            Id = id;
            People = new Participants(id, id);
            Window = People.OpenWindow();
            Window.SetPage("home");
            Window.OpenPage = (page, token) =>
            {
                var load = new Load(this, page, token);
                Loads.Add(load);
                return load.Task;
            };
            Area = Window.Share("list");
            Area.View = AreaView.Scrolled("list", 0, 0);
        }

        public string Id { get; }

        public Participants People { get; }

        public SharedWindow Window { get; }

        public SharedArea Area { get; }

        public PresenceLink Up { get; set; } = null!;

        public PresenceLink Down { get; set; } = null!;

        public List<Load> Loads { get; } = [];

        public List<string?> Shown { get; } = [];

        /// <summary>Opens another window on the same page and shares the same area in it.</summary>
        public SharedArea OpenSecondWindow()
        {
            SharedWindow window = People.OpenWindow();
            window.SetPage("home");
            return window.Share("list");
        }

        public Participant Find(Device other) => People.Find(other.Id)!;

        public void Follow(Device other) => Window.Follow(Find(other));

        public void ShowEverything(string item)
        {
            Area.Pointer = new Place("list", item, 0.5, 0.5);
            Area.Active = item;
            Area.Selection = [new SharedSelection("list", item)];
            Area.View = AreaView.AtItem("list", item);
        }

        public bool Send()
        {
            bool any = false;
            while (Up.TryTake(out PresenceUpdate update))
                any |= Down.Receive(update);
            return any;
        }

        public PresenceUpdate TakeDown(PresencePart part)
        {
            Assert.IsTrue(Down.TryTake(out PresenceUpdate update));
            Assert.AreEqual((byte)part, (byte)update.Part);
            return update;
        }
    }

    /// <summary>Keeps what this thread traces, and fails.</summary>
    private sealed class FailingListener : TraceListener
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;

        public List<string> Lines { get; } = [];

        public override void Write(string? message) => WriteLine(message);

        public override void WriteLine(string? message)
        {
            if (Environment.CurrentManagedThreadId != _thread)
                return;
            Lines.Add(message ?? "");
            throw new InvalidOperationException();
        }
    }

    private sealed class Load(Device device, string? page, CancellationToken token)
    {
        private readonly TaskCompletionSource<Action?> _done = new();

        public string? Page => page;

        public CancellationToken Token => token;

        public Task<Action?> Task => _done.Task;

        public void Finish() => _done.SetResult(() => device.Shown.Add(page));

        public void Refuse() => _done.SetResult(null);
    }
}
