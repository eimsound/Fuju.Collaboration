using Fuju.Accessibility;
using Fuju.Testing;
using static Fuju.Collaboration.PresenceUI;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>A counter and a note under other people's pointers, which no session and no list of members stands behind.</summary>
[TestClass]
public sealed class OverlayTests
{
    private static readonly Size Window = new(240, 160);
    private static readonly Color Ink = Color.Rgb(255, 0, 255);

    [TestMethod]
    public void OtherPointersLeaveThePageToItsUser()
    {
        var marks = new Signal<IReadOnlyList<PointerMark>>([]);
        int count = 0;
        using var ui = UITest.Mount(() => Stack(Counter(() => count++), Pointers(() => marks.Value)).AlignItems(Align.Stretch), Window);
        Rect add = UITest.BoundsOf(ui.FindByTestId("add"));
        Point note = UITest.CenterOf(ui.FindByTestId("note"));
        var tip = new Point(add.X + 20, add.Y + 10);

        // Ada's pointer and an agent's selection cross the note while it is typed in.
        ui.Focus("note");
        ui.Type("a");
        marks.Value = [Mark("ada", "Ada", note), Mark("agent", "Agent", null, new Rect(0, 0, 240, 160))];
        ui.Type("b");
        ui.Expect("note").HasValue("ab").IsFocused();

        // Ada's stops over the button, with the button selected: what is under them is still the button's to show.
        marks.Value = [Mark("ada", "Ada", tip, add)];
        ui.Window.Move(new Point(tip.X + 1, tip.Y + 1));
        ui.AdvanceTime(TimeSpan.FromSeconds(2));
        ui.ExpectText("Adds one").IsVisible();
        marks.Value = [Mark("ada", "Ada", new Point(tip.X + 5, tip.Y), add)];
        ui.AdvanceTime(TimeSpan.FromMilliseconds(50));
        ui.ExpectText("Adds one").IsVisible();

        // Clicked where the pointer and its name are drawn, as the window gets it: ui.Click would refuse a covered control.
        Assert.AreEqual(Ink, At(ui, tip.X + 8, tip.Y + 6));
        ui.Window.Click(new Point(tip.X + 8, tip.Y + 6));
        ui.Window.Click(UITest.CenterOf(ui.FindByText("Ada")));
        Assert.AreEqual(2, count);
        ui.Expect("add").IsFocused();

        // Assistive technologies meet the same window with the pointers as without them.
        string shown = Describe(ui);
        marks.Value = [];
        Assert.AreEqual(Describe(ui), shown);
    }

    [TestMethod]
    public void MovingAPointerNeitherLaysOutThePageNorAllocates()
    {
        IReadOnlyList<PointerMark>[] places = [[Mark("ada", "Ada", new Point(20, 20))], [Mark("ada", "Ada", new Point(90, 60))]];
        var marks = new Signal<IReadOnlyList<PointerMark>>([]);
        Outer outer = null!;
        using var ui = UITest.Mount(() => outer = new Outer(Stack(Counter(() => { }).TestId("page"), Pointers(() => marks.Value)).TestId("all")), Window);
        int arranged = outer.Arranged;

        marks.Value = places[0];
        ui.ExpectText("Ada").IsVisible();
        Allocations.AssertNone(20, i =>
        {
            marks.Value = places[i % 2];
            ui.RunUntilIdle();
        });
        marks.Value = [];
        ui.ExpectText("Ada").IsAbsent();

        Assert.AreEqual(arranged, outer.Arranged);
        Assert.AreEqual(UITest.BoundsOf(ui.FindByTestId("page")), UITest.BoundsOf(ui.FindByTestId("all")));
    }

    [TestMethod]
    [DataRow(LayoutDirection.LeftToRight)]
    [DataRow(LayoutDirection.RightToLeft)]
    public void AMarkStaysAtItsPlaceInTheWindow(LayoutDirection direction)
    {
        var above = new Signal<float>(0);
        using var ui = UITest.Mount(() => Column(
            Spacer().Height(() => above.Value),
            Stack(Counter(() => { }), Pointers(() => [Mark("ada", "Ada", new Point(40, 90), new Rect(100, 90, 60, 20)), Mark("ben", "Ben", new Point(230, 150))]))
                .Padding(new Insets(8, 0, 24, 0))).Direction(direction), Window);
        Rect ada = UITest.BoundsOf(ui.FindByText("Ada")), ben = UITest.BoundsOf(ui.FindByText("Ben"));
        Assert.IsTrue(ada.X > 40 && ada.Y > 90, "after and below the pointer");
        Assert.IsTrue(ben.Right <= Window.Width && ben.Bottom <= 150, "in the window and above the pointer, where there is no room below");

        // The page moves under them, which tells the layer nothing.
        above.Value = 30;
        Assert.AreEqual(ada, UITest.BoundsOf(ui.FindByText("Ada")));
        Assert.AreEqual(Ink, At(ui, 48, 96));
        Assert.AreEqual(Ink, At(ui, 130, 90));
        ui.Expect(ui.FindByText("Ben")).IsVisible();
    }

    [TestMethod]
    public void ALookOfItsOwnIsAPictureToo()
    {
        var status = new Signal<string>("Listening");
        var marks = new Signal<IReadOnlyList<PointerMark>>([Mark(1, "Ada", new Point(20, 20)), Mark(2, "Ada", new Point(120, 60))]);
        var look = new Badge(() => status.Value);
        using var ui = UITest.Mount(() => Stack(Counter(() => { }), Pointers(() => marks.Value, look)), Window);

        // Someone with two pointers has two marks. Each keeps what was built for it as the marks move and change places.
        Node[] badges = Badges(ui, "Listening");
        Assert.HasCount(2, badges);
        marks.Value = [Mark(2, "Ada", new Point(130, 60)), Mark(1, "Ada", new Point(20, 40))];
        status.Value = "Playing";
        CollectionAssert.AreEquivalent(badges, Badges(ui, "Playing"));

        // The button in it is out of reach, and what it shows is no longer read once its mark has gone.
        ui.Window.Click(UITest.CenterOf(badges[0]));
        for (int i = 0; i < 4; i++)
        {
            ui.Tab();
            Assert.IsFalse(badges.Any(b => b.Parent!.IsAncestorOrSelf(ui.FocusedNode)));
        }

        Assert.AreEqual(0, look.Pressed);
        marks.Value = [];
        Assert.IsEmpty(Badges(ui, "Playing"));
        int read = look.Read;
        status.Value = "Away";
        ui.RunUntilIdle();
        Assert.AreEqual(read, look.Read);
    }

    [TestMethod]
    public void FollowingIsStoppedByAnyMeansOfInput()
    {
        var followed = new Signal<string>("Ada");
        int stops = 0;
        using var ui = UITest.Mount(() => Stack(
            Column(StopFollowing(() => $"Stop following {followed.Value}", () => stops++).TestId("stop")),
            Pointers(() => [Mark("ada", "Ada", new Point(10, 10))])), Window);

        ui.Click("stop");
        ui.Press(Key.Enter); // The press gave it focus.
        ui.Press(Key.Space);
        Assert.AreEqual(3, stops);

        followed.Value = "Ben";
        ui.Expect(ui.FindByRole(SemanticRole.Button, "Stop following Ben")).IsVisible();
        ui.Audit();
    }

    private static Node Counter(Action add) => Column(
        Stack(Text("+1")).Width(200).Height(48).Clickable(add).ToolTip("Adds one").TestId("add"),
        TextField("").AccessibleName("Note").Width(200).TestId("note"));

    private static PointerMark Mark(object key, string name, Point? tip, params Rect[] selection) =>
        new(key, name, Ink) { Tip = tip, Selection = selection };

    private static Node[] Badges(UITest ui, string text)
    {
        ui.RunUntilIdle();
        return [.. ui.FindAll(n => n is TextNode t && t.Content == text)];
    }

    private static Color At(UITest ui, float x, float y)
    {
        ui.RunUntilIdle();
        var pixel = ui.Capture()[(int)x, (int)y];
        return Color.Rgb(pixel.R, pixel.G, pixel.B);
    }

    private static string Describe(UITest ui)
    {
        ui.RunUntilIdle();
        return Describe(ui.Accessibility);

        static string Describe(AccessibleElement element) =>
            $"{element.Role}:{element.Name}:{element.Value}({string.Join(", ", element.Children.Select(Describe))})";
    }

    /// <summary>What is around the page, which a change inside it must not lay out again.</summary>
    private sealed class Outer : Layout
    {
        public Outer(Node content) => AddChild(content);

        public int Arranged { get; private set; }

        protected override Size Arrange(LayoutChildren children, Constraints constraints)
        {
            Arranged++;
            return children[0].Measure(constraints.Loosen());
        }
    }

    private sealed class Badge(Func<string> status) : PointerLook
    {
        public int Pressed { get; private set; }

        public int Read { get; private set; }

        public override Node Tag(PointerMark mark) => Row(Text(() =>
        {
            Read++;
            return status();
        })).Clickable(() => Pressed++);
    }
}
