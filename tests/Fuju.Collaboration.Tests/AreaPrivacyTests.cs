using Fuju.Testing;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// What must not leave a window. Ben follows Ada from a device without an interface, and whatever is sent there is looked
/// through after everything she does and after every frame.
/// </summary>
[TestClass]
public sealed class AreaPrivacyTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void APageOnItsWayOutTellsNothing(bool isListLeaving)
    {
        var isHome = new Signal<bool>(false);
        Node diary = null!, entries = null!;
        using var ada = new Watched(people => Dynamic(() =>
        {
            if (isHome.Value)
                return Names(people, "home", "list");
            entries = Names(people, "secret", "entries");
            return diary = Leaving(isListLeaving ? entries : Column(entries));
        }), isPrivate: true);
        ada.Do(() => ada.Ui.Window.Move(new Point(50, 30)));
        ada.Settle();

        // The page has changed and the interface is about to. What the person does until then is still done on the old one.
        ada.Do(() => ada.Window.SetPage("home"));
        ada.Do(() => ada.Ui.Window.Move(new Point(50, 70)));
        ada.Do(() => ada.Ui.Window.Down(new Point(50, 70)));
        ada.Do(() => ada.Ui.Window.Up(new Point(50, 70)));
        isHome.Value = true;
        int frames = 0;
        for (ada.Do(() => ada.Ui.Window.Frame()); diary.IsExiting && frames < 1000; frames++)
        {
            // The application may still hear of the old page, of a field that loses the focus, say.
            ada.Do(() => entries.FindSharedArea()!.Active = "secret 1");
            ada.Do(() => entries.FindSharedArea()!.Selection = [new SharedSelection("entries", "secret 1")]);
            ada.Do(() => ada.Ui.Window.Frame());
        }

        Assert.IsGreaterThan(3, frames, "The page did not take its time to go.");
        ada.Settle();
        Assert.IsTrue(ada.Items.Contains("home 0"));
        Assert.IsFalse(ada.Items.Any(static item => item.StartsWith("secret", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void APageThatComesBackWhileItGoesIsSharedAgain()
    {
        var isOther = new Signal<bool>(false);
        Node page = null!;
        using var ada = new Watched(people =>
        {
            page = Leaving(Names(people, "page", "list"));
            Node other = Names(people, "other", "others");
            return Dynamic(() => isOther.Value ? other : page);
        });
        isOther.Value = true;
        ada.Do(() => ada.Ui.Window.Frame());
        ada.Do(() => ada.Ui.Window.Frame());
        Assert.IsTrue(page.IsExiting);
        Assert.IsNull(page.FindSharedArea()!.View);

        isOther.Value = false;
        ada.Settle();
        Assert.AreEqual("page 0", ada.View.Areas.Single().Item);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NothingInAPrivateItemIsTold(bool zooms)
    {
        ScrollViewNode view = null!;
        Node inside = null!;
        using var ada = new Watched(people => view = ScrollView(Column(
            Item("a", 100),
            Column(inside = Item("inside", 150), Names(people, "deep", "within").Height(450)).SharedItem(null),
            Item("b", 500)))
            .ZoomMode(zooms ? ScrollZoomMode.Enabled : ScrollZoomMode.Disabled).SharedArea(people, "list"));
        ada.Settle();
        Assert.AreEqual(zooms ? 0 : 1, ada.View.Areas.Count, "A region would tell where the private item is. The item before it does not.");

        foreach (float offset in new[] { 100, 180, 300, 600, 690 }) // From its start, where its first item is, to its end.
        {
            view.ScrollTo(0, offset);
            ada.Settle();
            Assert.AreEqual(0, ada.View.Areas.Count, $"The position {offset} is within the private item.");
        }

        view.ScrollTo(0, 100);
        ada.Settle();
        ada.Do(() => ada.Ui.Window.Move(new Point(50, 50)));
        ada.Do(() => ada.Ui.Window.Down(new Point(50, 50)));
        ada.Do(() => inside.FindSharedArea()!.Active = "inside");
        ada.Do(() => inside.FindSharedArea()!.Selection = [new SharedSelection("list", "inside", 0, 3)]);
        ada.Settle();
        ada.Do(() => ada.Ui.Window.Up(new Point(50, 50)));
        ada.Do(() => ada.Ui.Window.Move(new Point(50, 180))); // The list within.
        ada.Settle();
        Assert.IsNull(ada.AtBen.Pointer);

        ada.Window.Follow(ada.Ben);
        inside.FindSharedArea()!.Operated();
        Assert.IsNull(ada.Window.Following, "What the person does there is told to nobody, but ends following.");

        view.ScrollTo(0, 750);
        ada.Settle();
        Assert.AreEqual(1, ada.View.Areas.Count);
        Assert.AreEqual("b", ada.AtBen.Pointer!.Value.Item);
        CollectionAssert.IsSubsetOf(ada.Items.ToArray(), new[] { "a", "b" });
    }

    [TestMethod]
    public void APopupIsSharedOnlyOnThePageItWasOpenedOn()
    {
        Node inside = null!;
        using var ada = new Watched(people => Column(
            Names(people, "home", "list"),
            ShowPopup(static () => true, () => inside = Names(people, "secret", "popup").Width(100), new PopupOptions { LightDismiss = false })), isPrivate: true);

        ada.Do(() => ada.Window.SetPage("home"));
        ada.Settle();
        Assert.IsTrue(inside.IsMounted);
        Assert.IsTrue(ada.Items.Contains("home 0"));
        Assert.IsFalse(ada.Items.Any(static item => item.StartsWith("secret", StringComparison.Ordinal)));
    }

    private static Node Item(string name, float height) => Stack(Text(name)).Width(200).Height(height).SharedItem(name);

    private static Node Leaving(Node page) => page.Exit(static style => style.Opacity(0));

    private static ListNode<int, int> Names(Participants people, string name, string area) =>
        List(static () => Enumerable.Range(0, 100), static id => id, id => Stack(Text($"{name} {id}")).Height(40).SharedItem($"{name} {id}"))
            .Height(200).SharedArea(people, area);

    /// <summary>Ada's window, and all that Ben's device was ever sent of it.</summary>
    private sealed class Watched : IDisposable
    {
        private readonly Participants _ada = new("ada", "Ada"), _ben = new("ben", "Ben");
        private readonly PresenceLink _toBen, _toAda;

        public Watched(Func<Participants, Node> ada, bool isPrivate = false)
        {
            Ben = _ada.Add("ben", "Ben");
            Ui = UITest.Mount(() => ada(_ada), new Size(200, 200));
            Window.SetPage("first", isPrivate);
            _toBen = _ada.ConnectTo(Ben);
            _toAda = _ben.ConnectToHost();
            Settle();
            _ben.OpenWindow().Follow(AtBen);
            Settle();
        }

        public UITest Ui { get; }

        public SharedWindow Window => _ada.WindowIn(Ui.Host);

        public Participant Ben { get; }

        public Participant AtBen => _ben.Find("ada")!;

        public SharedView View => AtBen.View;

        /// <summary>The names of all items that were ever sent, whether Ben's device kept them or not.</summary>
        public HashSet<string> Items { get; } = [];

        public void Do(Action act)
        {
            act();
            Carry();
        }

        public void Settle()
        {
            do
                Ui.RunAnimations();
            while (Carry());
        }

        private bool Carry()
        {
            bool isNew = false;
            while (_toBen.TryTake(out PresenceUpdate update))
            {
                Items.UnionWith(new[] { update.Pointer?.Item, update.Active?.Item }.OfType<string>());
                Items.UnionWith((update.Selection ?? []).Select(static selected => selected.Item));
                Items.UnionWith(update.View.Areas.Select(static area => area.Item).OfType<string>());
                isNew |= _toAda.Receive(update);
            }

            while (_toAda.TryTake(out PresenceUpdate update))
                isNew |= _toBen.Receive(update);
            return isNew;
        }

        public void Dispose() => Ui.Dispose();
    }
}
