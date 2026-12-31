using Fuju.Input;
using Fuju.Platform;
using Fuju.Testing;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// Shared areas on real nodes: Ada and Ben have an interface each, side by side in one test window, and what one may know
/// of the other goes across directly.
/// </summary>
[TestClass]
public sealed class AreaTests
{
    [TestMethod]
    public void AFollowerSeesTheSamePartOfTheSameRowInAnotherOrderAndAtOtherHeights()
    {
        ListNode<int, int> ada = null!, ben = null!;
        var known = new Signal<int[]>([.. Enumerable.Range(0, 200).Reverse().Where(static id => id != 150)]);
        using var pair = new Pair(
            people => ada = Rows(people, static () => Enumerable.Range(0, 200), static _ => 40.3f).Padding(0, 16),
            people => ben = Rows(people, () => known.Value, static id => 30.7f + (id % 7 * 20)));
        pair.BenWindow.Follow(pair.AdaAtBen);

        ada.ScrollTo(0, 100.25f * 40.3f); // A quarter of row 100 is out of sight. Ben has no node for it yet.
        pair.Settle();
        Rect row = pair.At("ben", 100);
        Assert.AreEqual(-0.25f * row.Height, row.Y, 0.05f);

        ada.ScrollBy(0, 1.625f * 40.3f); // Seven eighths of row 101. It is above the other one in Ben's list.
        pair.Settle();
        row = pair.At("ben", 101);
        Assert.AreEqual(-0.875f * row.Height, row.Y, 0.05f);

        ada.ScrollBy(0, 0.12f * 40.3f); // Less than a pixel of row 101 is left in sight.
        pair.Settle();
        row = pair.At("ben", 101);
        Assert.AreEqual(-0.995f * row.Height, row.Y, 0.05f);

        ada.ScrollTo(0, 150.5f * 40.3f); // Ben's list does not have this row, so it stays where it is.
        pair.Settle();
        Assert.AreEqual(row, pair.At("ben", 101));
        known.Value = [.. Enumerable.Range(0, 200).Reverse()];
        pair.Settle();
        row = pair.At("ben", 150);
        Assert.AreEqual(-0.5f * row.Height, row.Y, 0.05f, "The news of where Ada is came before the row did.");
    }

    [TestMethod]
    public void AFollowerGoesOnToAnotherRowAsSoonAsOneIsRemovedThoughThatFadesOut()
    {
        ListNode<int, int> ada = null!;
        var rows = new Signal<int[]>([.. Enumerable.Range(0, 200)]);
        using var pair = new Pair(
            people => ada = List(() => rows.Value, static id => id, static id => Stack(Text($"{id}")).Height(40).SharedItem(id)
                    .Exit(static s => s.Opacity(0), Fuju.Fluent.FluentMotion.ControlNormal))
                .SharedArea(people, "list"),
            people => Rows(people, static () => Enumerable.Range(0, 200), static _ => 40));
        pair.BenWindow.Follow(pair.AdaAtBen);
        ada.ScrollTo(0, 100 * 40);
        pair.Settle();

        rows.Value = [.. rows.Value.Where(static id => id != 100)]; // The rows after it stay where they are.
        pair.Ui.Window.Frame();
        pair.Carry();
        Assert.AreEqual("99", pair.AdaAtBen.View.Areas.Single().Item);
    }

    [TestMethod]
    public void AFollowerSeesTheSameRowsBelowAPinnedHeaderAndWithinPadding()
    {
        ListNode<int, int> ada = null!, ben = null!;
        IReadOnlyList<PointerMark> marks = [];
        using var pair = new Pair(
            people => ada = Sections(people, header: 24.4f, row: 40.3f),
            people => Stack(
                ben = Sections(people, header: 36.6f, row: 60.7f).Padding(0, 20),
                Text(() => $"{(marks = people.Marks(static _ => Color.Black)).Count}")));
        pair.BenWindow.Follow(pair.AdaAtBen);

        ada.ScrollToIndex(13);
        pair.Settle();
        ada.ScrollBy(0, 20.15f); // Half of row 13 is under the header.
        pair.Settle();
        Assert.AreEqual(20, pair.At("ben", 10).Y);
        Assert.AreEqual(pair.At("ben", 10).Bottom, pair.At("ben", 13).Y + 30.35f, 0.05f);

        pair.BenWindow.StopFollowing();
        pair.AdaWindow.Follow(pair.BenAtAda);
        ben.ScrollToIndex(25);
        pair.Settle();
        ben.ScrollBy(0, 15);
        pair.Settle();
        Assert.AreEqual(pair.At("ada", 20).Bottom, pair.At("ada", 25).Y + 10, 0.05f);

        pair.AdaWindow.StopFollowing();
        ada.ScrollTo(0, 0);
        ben.ScrollToIndex(2);
        pair.Settle();
        pair.Ui.Window.Move(UITest.CenterOf(pair.Ui.FindByTestId("ada1")));
        pair.Settle();
        Assert.AreEqual("1", pair.AdaAtBen.Pointer!.Value.Item);
        Assert.AreEqual(0, marks.Count, "Row 1 is under the header, where a pointer would seem to be on that.");
        ben.ScrollBy(0, -60);
        pair.Settle();
        Assert.AreEqual(pair.At("ben", 1).Y + 30.35f, marks.Single().Tip!.Value.Y, 0.05f);

        static ListNode<int, int> Sections(Participants people, float header, float row) =>
            Rows(people, static () => Enumerable.Range(0, 200), id => id % 10 == 0 ? header : row).StickyHeaders(static id => id % 10 == 0);
    }

    [TestMethod]
    public void SelectedTextIsMarkedOnEachOfItsLinesInSight()
    {
        Node ada = null!;
        TextEditorNode text = null!;
        ScrollViewNode ben = null!;
        IReadOnlyList<PointerMark> marks = [];
        string lines = string.Join('\n', Enumerable.Range(0, 30).Select(static i => i % 3 == 0 ? "" : "words that take more than a line"));
        using var pair = new Pair(
            people => ada = Text("").SharedArea(people, "notes"),
            people => Stack(
                (ben = ScrollView(Column(
                    PasswordBox("secret").TestId("password").SharedItem("password"),
                    text = TextArea(lines).Height(3000).SharedItem("text")))).Height(120).SharedArea(people, "notes"),
                Text(() => $"{(marks = people.Marks(static _ => Color.Black)).Count}")));

        Select("text", 400, 3); // From the middle of a word to that of another, far below.
        pair.Settle();
        IsMarked(3, 400);
        Assert.AreEqual(At(3).X, marks[0].Selection[0].X, 0.05f);

        ben.ScrollBy(0, 211); // The marks are at the lines in the very frame that shows these there.
        pair.Ui.Window.Frame();
        IsMarked(3, 400);

        Select("text", 5, 5); // A text cursor.
        ben.ScrollTo(0, 0);
        pair.Settle();
        Assert.AreEqual(0, marks[0].Selection.Single().Width);
        Assert.AreEqual(At(5).X, marks[0].Selection.Single().X, 0.05f);

        Select("password", 2, 4); // Where its characters are is nobody's business.
        pair.Settle();
        Assert.AreEqual(pair.Ui.FindByTestId("password").BoundsInWindow, marks[0].Selection.Single());

        void Select(string item, int anchor, int caret) =>
            ada.FindSharedArea()!.Selection = [new SharedSelection("notes", item, anchor, caret)];

        Rect At(int index)
        {
            Rect at = ((ITextInputTarget)text).TextBounds(index, 0);
            return new Rect(text.PointToWindow(at.Origin), at.Size);
        }

        // Ask for each selected character until the lines pass the bottom of the view.
        void IsMarked(int start, int end)
        {
            Rect[] inSight = [.. Enumerable.Range(start, end - start).Select(At)
                .TakeWhile(static at => at.Y < 120).Where(static at => at.Bottom > 0)
                .Select(static at => new Rect(0, MathF.Max(at.Y, 0), 0, MathF.Min(at.Bottom, 120) - MathF.Max(at.Y, 0))).Distinct()];
            Assert.IsGreaterThan(3, inSight.Length);
            CollectionAssert.AreEqual(inSight, marks.Single().Selection.Select(static at => new Rect(0, at.Y, 0, at.Height)).ToArray());
        }
    }

    [TestMethod]
    public void TheFirstFrameWithALongRowShowsThePartOfItThatIsFollowed()
    {
        ListNode<int, int> ada = null!;
        using var pair = new Pair(
            people => ada = Rows(people, static () => Enumerable.Range(0, 200), static _ => 40),
            people => Rows(people, static () => Enumerable.Range(0, 200), static id => id == 100 ? 1000 : 30));
        pair.BenWindow.Follow(pair.AdaAtBen);
        pair.Settle();

        ada.ScrollTo(0, (100 * 40) + 30); // Three quarters of row 100, which Ben's list has never created.
        Node? row = null;
        for (int i = 0; i < 10 && row is null; i++)
        {
            pair.Ui.Window.Frame();
            pair.Carry();
            row = pair.Ui.TryFind(static node => node.TestIdentifier == "ben100");
        }

        Assert.IsNotNull(row);
        Assert.AreEqual(-750, row.BoundsInWindow.Y, 0.05f);
    }

    [TestMethod]
    public void AFlickFromBeforeAndTheProgramDoNotTakeAFollowerElsewhere()
    {
        ListNode<int, int> ada = null!, ben = null!;
        using var pair = new Pair(
            people => ada = Rows(people, static () => Enumerable.Range(0, 200), static _ => 40),
            people => ben = Rows(people, static () => Enumerable.Range(0, 200), static _ => 40));
        pair.BenWindow.Follow(pair.AdaAtBen);
        ada.ScrollTo(0, 100);
        pair.Settle();

        // What is left of a flick from before.
        pair.Ui.Window.Scroll(new ScrollEvent(UITest.CenterOf(ben), 0, 50) { IsPrecise = true, IsMomentum = true });
        pair.Ui.Window.Frame();
        Assert.AreEqual(ada.ScrollOffset, ben.ScrollOffset);

        ben.ScrollBy(0, 40); // The program.
        pair.Settle();
        Assert.AreEqual(ada.ScrollOffset, ben.ScrollOffset);
        Assert.AreEqual(pair.AdaAtBen, pair.BenWindow.Following);
    }

    [TestMethod]
    public void APointerIsShownAtTheSameContentAndOnlyWhereItIsShared()
    {
        ListNode<int, int> ada = null!, ben = null!;
        IReadOnlyList<PointerMark> marks = [];
        using var pair = new Pair(
            people => Column(
                (ada = Rows(people, static () => Enumerable.Range(0, 200), static _ => 40)).Height(160),
                Text("Chat").TestId("chat")),
            people => Stack(
                ben = Rows(people, static () => Enumerable.Range(0, 200).Reverse().Skip(190), static _ => 24),
                Text(() => $"{(marks = people.Marks(static _ => Color.Black)).Count}")));
        Rect row = pair.At("ada", 2);
        var at = new Point(row.X + (row.Width * 0.25f), row.Y + (row.Height * 0.75f));

        pair.Ui.Window.Move(at);
        pair.Settle();
        Rect there = pair.At("ben", 2);
        Assert.AreEqual("Ada", marks.Single().Name);
        Assert.AreEqual(there.X + (there.Width * 0.25f), marks[0].Tip!.Value.X, 0.05f);
        Assert.AreEqual(there.Y + (there.Height * 0.75f), marks[0].Tip!.Value.Y, 0.05f);

        ben.ScrollBy(0, 40); // The pointer stays with the row, also in the frame that scrolls.
        pair.Ui.Window.Frame();
        Assert.AreEqual(there.Y - 40, pair.At("ben", 2).Y);
        there = pair.At("ben", 2);
        Assert.AreEqual(there.Y + (there.Height * 0.75f), marks.Single().Tip!.Value.Y, 0.05f);
        pair.Settle();

        pair.Ui.Window.Down(at); // The item a person holds is marked for as long as they hold it.
        pair.Settle();
        Assert.AreEqual(there, marks.Single().Selection.Single());
        pair.Ui.Window.Up(at);
        pair.Settle();
        Assert.AreEqual(0, marks.Single().Selection.Count);

        ada.ScrollBy(0, 40); // The pointer rests, and another row comes under it.
        pair.Settle();
        Assert.AreEqual(pair.At("ben", 3).Y + (there.Height * 0.75f), marks.Single().Tip!.Value.Y, 0.05f);

        ada.ScrollBy(0, 4 * 40); // Row 7 is private.
        pair.Settle();
        Assert.IsNull(pair.AdaAtBen.Pointer);

        ada.ScrollBy(0, 40);
        pair.Settle();
        Assert.AreEqual("8", pair.AdaAtBen.Pointer!.Value.Item);

        pair.Ui.Hover("chat");
        pair.Settle();
        Assert.IsNull(pair.AdaAtBen.Pointer);
        Assert.AreEqual(0, marks.Count);
    }

    [TestMethod]
    public void ACanvasShowsTheSameContentAtAnotherSizeAndZoom()
    {
        ScrollViewNode ada = null!;
        var ben = new Signal<Rect>(new Rect(0, 0, 50, 25)); // What Ben sees of a canvas that pans and zooms itself.
        IReadOnlyList<PointerMark> marks = [];
        using var pair = new Pair(
            people => ada = ScrollView(Text("").Width(1000).Height(1000), ScrollAxes.Both)
                .ZoomMode(ScrollZoomMode.Enabled).SharedArea(people, "board"),
            people => Stack(
                Text("").Width(200).Height(100).AlignSelf(Align.Start).SharedArea(people, "board", () => ben.Value, Show),
                Text(() => $"{(marks = people.Marks(static _ => Color.Black)).Count}")));

        ada.ChangeZoom(2);
        ada.ScrollTo(600, 800);
        pair.Ui.Window.Move(new Point(50, 100)); // Over (325, 450).
        pair.BenWindow.Follow(pair.AdaAtBen);
        pair.Settle();
        Assert.AreEqual(new Rect(250, 400, 200, 100), ben.Value, "Ada sees (300, 400) to (400, 500).");
        Assert.AreEqual(new Point(200 + 75, 50), marks.Single().Tip);

        pair.BenWindow.StopFollowing();
        pair.AdaWindow.Follow(pair.BenAtAda);
        ben.Value = new Rect(100, 100, 400, 200);
        pair.Settle();
        Assert.AreEqual(0.5f, ada.ZoomFactor, 0.001f);
        Assert.AreEqual(new Point(50, 0), ada.ScrollOffset, "All of it fits in, in the middle.");

        // A canvas 200 by 100: as much of it as shows the whole region.
        void Show(Rect region)
        {
            float width = MathF.Max(region.Width, region.Height * 2);
            ben.Value = new Rect(region.X + ((region.Width - width) / 2), region.Y + (region.Height / 2) - (width / 4), width, width / 2);
        }
    }

    [TestMethod]
    public void AFollowedPageOpensOnceThePressIsOverAndItsClickHandled()
    {
        var done = new List<string>();
        using var pair = new Pair(
            people => Rows(people, static () => [1], static _ => 40),
            people => Column(
                Rows(people, static () => [1], static _ => 40).Height(100),
                Text("Send").TestId("send").Clickable(() => done.Add("sent")).Focusable(false),
                TextField().TestId("chat")));
        SharedWindow window = pair.BenWindow;
        window.OpenPage = (page, _) => Task.FromResult<Action?>(() => done.Add($"opened {page}"));
        window.Follow(pair.AdaAtBen);
        pair.Settle();
        Point send = UITest.CenterOf(pair.Ui.FindByTestId("send"));

        pair.Ui.Window.Down(send);
        pair.AdaWindow.SetPage("second");
        pair.Settle();
        Assert.AreEqual(0, done.Count, "What is pressed would have gone.");
        pair.Ui.Window.Up(send);
        pair.Settle();
        CollectionAssert.AreEqual(new[] { "sent", "opened second" }, done);

        pair.Ui.Focus("chat");
        pair.Ui.Window.CompositionStart();
        pair.Ui.Window.CompositionUpdate("ni", 2, 0);
        pair.Settle();
        pair.AdaWindow.SetPage("first");
        pair.Settle();
        Assert.AreEqual(2, done.Count, "What is composed would have gone.");
        pair.Ui.Window.CompositionEnd();
        pair.Settle();
        Assert.AreEqual("opened first", done[^1]);
    }

    /// <summary>A list of numbers. Row 7 is private.</summary>
    private static ListNode<int, int> Rows(Participants people, Func<IEnumerable<int>> order, Func<int, float> height)
    {
        string who = people.Local!.Id;
        return List(order, static id => id, id =>
        {
            StackLayout row = Stack(Text($"{id}")).Height(height(id)).TestId(who + id);
            return id == 7 ? row.SharedItem(null) : row.SharedItem(id);
        }).SharedArea(people, "list");
    }

    /// <summary>Ada, whose device is the host, on the left, and Ben on the right.</summary>
    private sealed class Pair : IDisposable
    {
        private readonly Participants _ada = new("ada", "Ada"), _ben = new("ben", "Ben");
        private readonly PresenceLink _toBen, _toAda;

        public Pair(Func<Participants, Node> ada, Func<Participants, Node> ben)
        {
            BenAtAda = _ada.Add("ben", "Ben");
            _toBen = _ada.ConnectTo(BenAtAda);
            _toAda = _ben.ConnectToHost();
            Ui = UITest.Mount(
                () => Row(ada(_ada).Width(200).Height(200), ben(_ben).Width(200).Height(200)).AlignItems(Align.Start), new Size(400, 200));
            Settle();
        }

        public UITest Ui { get; }

        public SharedWindow AdaWindow => _ada.WindowIn(Ui.Host);

        public SharedWindow BenWindow => _ben.WindowIn(Ui.Host);

        public Participant AdaAtBen => _ben.Find("ada")!;

        public Participant BenAtAda { get; }

        public Rect At(string who, int row) => Ui.FindByTestId(who + row).BoundsInWindow;

        /// <summary>Carries everything across until nobody has anything to say and nothing moves.</summary>
        public void Settle()
        {
            do
                Ui.RunAnimations(); // Past the fading of a scroll bar, which would hold back the frames after it.
            while (Carry());
        }

        /// <summary>Carries across what there is to say now. False if there was nothing new.</summary>
        public bool Carry()
        {
            bool isNew = false;
            while (_toBen.TryTake(out PresenceUpdate update))
                isNew |= _toAda.Receive(update);
            while (_toAda.TryTake(out PresenceUpdate update))
                isNew |= _toBen.Receive(update);
            return isNew;
        }

        public void Dispose() => Ui.Dispose();
    }
}
