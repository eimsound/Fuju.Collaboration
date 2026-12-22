using CounterSample;
using Fuju.Accessibility;
using Fuju.Testing;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// The counter sample's own interface, pressed and read as two people do: Ada joins where the host runs, Ben over a
/// connection.
/// </summary>
[TestClass]
public sealed class CounterUiTests
{
    [TestMethod]
    public void TwoPeopleWhoPressAtTheSameNumberBothCount()
    {
        using UITest ui = UITest.Mount(() => new CounterDemo());
        WaitForBoth(ui, "0");

        // Both press while they still see 0. If each asked for "one more than I see", the number would end at 1.
        Press(ui, "add:ada");
        Press(ui, "add:ben");

        WaitForBoth(ui, "2");
        ui.Expand("details:ada");
        ui.Expand("details:ben");
        WaitFor(ui, "added:ada", "Added by you: 1");
        WaitFor(ui, "added:ben", "Added by you: 1");
        ui.Audit();
    }

    [TestMethod]
    public void QuickPressesOfOnePersonAllCount()
    {
        using UITest ui = UITest.Mount(() => new CounterDemo());
        WaitForBoth(ui, "0");

        // Four presses before the first answer can arrive: the button must not wait for it.
        for (int i = 0; i < 4; i++)
            Press(ui, "add:ben");

        WaitForBoth(ui, "4");
        ui.Expand("details:ada");
        ui.Expand("details:ben");
        WaitFor(ui, "added:ben", "Added by you: 4");
        ui.Expect("added:ada").HasText("Added by you: 0");
    }

    [TestMethod]
    public void OpeningDetailsIsNotShared()
    {
        using UITest ui = UITest.Mount(() => new CounterDemo());
        WaitForBoth(ui, "0");

        ui.Expand("details:ada");
        ui.Click("add:ada"); // Reaches Ben after anything the opening could have sent.
        WaitForBoth(ui, "1");

        ui.Expect("details:ada").IsExpanded();
        ui.Expect("details:ben").IsCollapsed();
        ui.Expect("added:ben").IsAbsent();

        ui.Expand("details:ben");
        ui.Collapse("details:ada");
        ui.Click("add:ben");
        WaitForBoth(ui, "2");

        ui.Expect("details:ada").IsCollapsed();
        ui.Expect("details:ben").IsExpanded();
    }

    [TestMethod]
    public void ARefusalIsShownToThePersonWhoPressedAndTheNumberStays()
    {
        // The sample's host accepts every press a person gets to make, so this one takes its place: one is its limit.
        int number = 0;
        Host host = null!;
        Task<Session[]> joining = null!;
        using UITest ui = UITest.Mount(() =>
        {
            host = new Host(CounterContract.Name);
            host.Expose(CounterContract.Count, Codecs.Int32, () => number, _ => true)
                .On(CounterContract.Add, Codecs.Int32, _ => true, (_, amount) =>
                {
                    if (number == 1)
                        return Decision.Reject("One is enough.");
                    number += amount;
                    return Decision.Done;
                });
            joining = Task.WhenAll(host.JoinLocalAsync("ada"), host.JoinLocalAsync("ben"));
            return Await(
                _ => joining,
                loading: () => Text("Joining"),
                error: e => Text(e.Message),
                content: people => Row(new CounterView(people[0]), new CounterView(people[1])));
        });
        WaitForBoth(ui, "0");
        ui.Click("add:ada");
        WaitForBoth(ui, "1");

        ui.Click("add:ben");
        WaitFor(ui, "problem:ben", "Not added. One is enough.");
        Assert.AreEqual(LiveRegion.Polite, ui.AccessibleElementOf(ui.FindByTestId("problem:ben"))?.Live);
        ui.Expect("problem:ada").IsAbsent();
        ui.Expect("count:ada").HasText("1");
        ui.Expect("count:ben").HasText("1");
        ui.Audit();

        foreach (Session session in ui.Await(joining))
            ui.Await(session.DisposeAsync().AsTask());
        ui.Await(host.DisposeAsync().AsTask());
    }

    /// <summary>Presses a button and runs nothing, so that the next press meets the window as it still is.</summary>
    private static void Press(UITest ui, string button) =>
        ui.Window.Click(UITest.CenterOf(ui.FindByTestId(button)));

    private static void WaitForBoth(UITest ui, string number)
    {
        WaitFor(ui, "count:ada", number);
        WaitFor(ui, "count:ben", number);
    }

    /// <summary>Runs the window until a text says what it should: answers and readings come from other threads.</summary>
    private static void WaitFor(UITest ui, string text, string content) =>
        ui.RunUntil(() => ui.TryFind(node => node.TestIdentifier == text) is TextNode shown && shown.Content == content);
}
