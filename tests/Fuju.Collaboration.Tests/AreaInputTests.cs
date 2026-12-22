using Fuju.Accessibility;
using Fuju.Input;
using Fuju.Platform;
using Fuju.Testing;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// What a person does in a window counts where they do it, whatever handles it there, and in a popup as well. Ben is the
/// person. He follows an agent, which has no window.
/// </summary>
[TestClass]
public sealed class AreaInputTests
{
    private readonly Participants _people = new("ben", "Ben");
    private readonly Participant _agent;
    private int _pages;

    public AreaInputTests()
    {
        _agent = _people.Add("agent", "Agent", isAgent: true);
        _agent.View = new SharedView(null, AreaView.Scrolled("list", 0, 0));
    }

    [TestMethod]
    public void EveryInputInAnAreaOrInAPopupFromItEndsFollowingAndNoneElsewhereDoes()
    {
        var open = new Signal<string>("");
        using var ui = UITest.Mount(
            () => Row(Part("list").SharedArea(_people, "list"), Part("chat")).AlignItems(Align.Start), new Size(500, 400));
        SharedWindow window = _people.WindowIn(ui.Host);

        foreach (string part in new[] { "list", "chat" })
        {
            Act("a drop", part, () => ui.DropText(ui.FindByTestId(part + " button"), "text"));
            ActIn(part, ui.Window);
            open.Value = part;
            ui.RunUntilIdle();
            ActIn(part + " popup", ui.Window.Popups.Single());
            open.Value = "";
            ui.RunUntilIdle();
        }

        Node Part(string id) => Column(
            Controls(id),
            ShowPopup(() => open.Value == id, () => Controls(id + " popup"), new PopupOptions { LightDismiss = false }));

        static Node Controls(string id) => Column(
            Text("OK").TestId(id + " button").Clickable(static () => { }).OnDrop(static _ => { }),
            ScrollView(Text("").Width(80).Height(500)).Height(30).TestId(id + " scroller"),
            TextField().TestId(id + " field"));

        void ActIn(string place, TestWindow at)
        {
            Point over = UITest.CenterOf(ui.FindByTestId(place + " scroller"));
            Act("the wheel over something that scrolls by itself", place, () => at.Scroll(over, 0, 10));
            Act("a pinch nothing takes", place, () => at.Pinch(new PinchEvent(PinchPhase.Started, over, 1)));
            Act("a key", place, () =>
            {
                ui.Focus(place + " button");
                ui.Press(Key.PageDown);
            });
            Act("an on-screen keyboard", place, () =>
            {
                ui.Focus(place + " field");
                ui.Window.Type("a");
            });
            Act("an input method", place, () =>
            {
                ui.Focus(place + " field");
                ui.Window.CompositionStart();
                ui.Window.CompositionUpdate("ni", 2, 0);
                ui.Window.CompositionEnd();
            });
            Act("assistive technology", place, () => Ask(place, SemanticAction.Click));
            Assert.IsTrue(IsFollowingAfter(() => Ask(place, SemanticAction.Focus)), $"a screen reader that comes by, {place}");
            Assert.IsTrue(IsFollowingAfter(() => at.Scroll(over, 0, 0)), $"fingers that rest on a trackpad, {place}");
        }

        void Ask(string place, SemanticAction action) =>
            ui.PerformAccessibilityAction(ui.AccessibleElementOf(ui.FindByTestId(place + " button"))!, action);

        void Act(string input, string place, Action run) =>
            Assert.AreEqual(place.StartsWith("chat", StringComparison.Ordinal), IsFollowingAfter(run), $"{input}, {place}");

        bool IsFollowingAfter(Action run)
        {
            window.Follow(_agent);
            ui.RunUntilIdle();
            run();
            ui.RunUntilIdle();
            return window.Following is not null;
        }
    }

    [TestMethod]
    public void WhatIsHeldIsInUseAndKeepsAPageWaitingUntilItIsReleasedWhereverThePointerGoes()
    {
        var isOpen = new Signal<bool>(false);
        using var ui = UITest.Mount(
            () => Row(
                Column(
                    Text("Send").TestId("send").Clickable(static () => { }),
                    ShowPopup(() => isOpen.Value, () => Text("Menu"),
                        new PopupOptions { Margin = 10, Dismissed = () => isOpen.Value = false }),
                    ScrollView(Text("").Width(80).Height(500)).Height(100).TestId("chat")).Padding(40).Width(200),
                Column(Text("Item").TestId("item").SharedItem("item")).SharedArea(_people, "list")).AlignItems(Align.Start),
            new Size(400, 300));
        Point item = UITest.CenterOf(ui.FindByTestId("item")), chat = UITest.CenterOf(ui.FindByTestId("chat")), outside = new(-20, 20);
        Point panned = new(chat.X, chat.Y - 30);
        SharedArea area = ui.FindByTestId("item").FindSharedArea()!;

        ui.Window.Down(item);
        ui.Window.Move(outside);
        ui.RunUntilIdle();
        Assert.AreEqual("item", area.Active);
        ui.Window.Up(outside);
        ui.RunUntilIdle();
        Assert.IsNull(area.Active);

        SharedWindow window = Follow(ui);
        ui.Window.Down(chat);
        ui.Window.Move(outside);
        Waits(ui, window, "a mouse that has left the window", () => ui.Window.Up(outside));
        ui.Window.TouchDown(chat);
        ui.Window.TouchMove(panned);
        Waits(ui, window, "a finger that pans", () => ui.Window.TouchUp(panned));
        ui.Focus("send");
        ui.Window.KeyDown(Key.Space);
        Waits(ui, window, "a key", () => ui.Window.KeyUp(Key.Space));
        ui.Window.KeyDown(Key.Space);
        Waits(ui, window, "a key, until the window loses the keyboard", () => ui.WindowFocused = false);
        ui.WindowFocused = true;

        // In the margin around what a popup shows. The popup goes, and the release is lost with it.
        isOpen.Value = true;
        ui.RunUntilIdle();
        ui.Window.Popups.Single().Down(new Point(15, 3));
        Assert.IsTrue(window.IsBusy);
        Assert.IsFalse(isOpen.Value);
        ui.RunUntilIdle();
        Assert.AreEqual(GoOn(ui), window.Page);
    }

    [TestMethod]
    public void AnInputMethodKeepsAPageWaitingFromBeforeItHasATextUntilItEndsOrItsPopupCloses()
    {
        var isOpen = new Signal<bool>(false);
        using var ui = UITest.Mount(() => Column(
            TextField().TestId("field"),
            PasswordBox("").TestId("password"),
            ShowPopup(() => isOpen.Value, () => TextField().TestId("inside"), new PopupOptions { LightDismiss = false })),
            new Size(300, 300));

        // The window is not anybody's yet, so nobody hears this one begin.
        ui.Focus("field");
        ui.Window.CompositionStart();
        ui.Window.CompositionUpdate("ni", 2, 0);
        ui.RunUntilIdle();
        SharedWindow window = Follow(ui);
        Waits(ui, window, "one from before", ui.Window.CompositionEnd);

        ui.Window.CompositionStart();
        Waits(ui, window, "no text yet", null);
        ui.Window.CompositionUpdate("ni", 2, 0);
        ui.Window.CompositionUpdate("", 0, 0);
        Waits(ui, window, "no text any more", ui.Window.CompositionEnd);
        ui.Focus("password");
        ui.Window.CompositionStart();
        ui.Window.CompositionUpdate("n", 1, 0);
        Waits(ui, window, "a password", ui.Window.CompositionEnd);

        isOpen.Value = true;
        ui.RunUntilIdle();
        ui.Focus("inside");
        ui.Window.CompositionStart();
        Waits(ui, window, "a popup that closes", () => isOpen.Value = false);
    }

    private SharedWindow Follow(UITest ui)
    {
        SharedWindow window = _people.WindowIn(ui.Host);
        window.OpenPage = static (_, _) => Task.FromResult<Action?>(static () => { });
        window.Follow(_agent);
        return window;
    }

    /// <summary>The agent goes to another page.</summary>
    private string GoOn(UITest ui)
    {
        string page = $"page {++_pages}";
        _agent.View = new SharedView(page);
        ui.RunUntilIdle();
        return page;
    }

    /// <summary>What the person does now keeps the page the agent goes to from opening until it is over.</summary>
    private void Waits(UITest ui, SharedWindow window, string what, Action? end)
    {
        ui.RunUntilIdle();
        string page = GoOn(ui);
        Assert.AreNotEqual(page, window.Page, what);
        if (end is null)
            return;
        end();
        ui.RunUntilIdle();
        Assert.AreEqual(page, window.Page, what);
    }
}
