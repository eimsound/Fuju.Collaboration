using Fuju.Fluent;
using Fuju.Testing;
using static Fuju.Fluent.FluentUI;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// What a person sees while the host has not answered yet: Fuju's own slider and text field, bound to
/// <see cref="PendingValue{T}"/> and <see cref="TextDraft"/>, with the test in the host's place.
/// </summary>
[TestClass]
public sealed class FeedbackTests
{
    // ---- A value set here ----

    [TestMethod]
    public void AFastDragBackToWhereItBeganSubmitsTheLastValueAndNeverShowsAnEarlierOne()
    {
        var host = new ValueHost();
        PendingValue<double> number = host.Number;
        number.Load(1, 0);
        using var ui = MountSlider(number);
        ui.Audit();

        // The thumb goes to 5 and back to the value the host still has, before any answer.
        Point rest = UITest.CenterOf(ui.FindByTestId<SliderNode>("number").Thumb);
        ui.Window.Move(rest);
        ui.Window.Down(rest);
        ui.Window.Move(new Point(rest.X + 5, rest.Y));
        ui.Expect("number").HasValue(5);
        ui.Window.Move(rest);
        ui.Window.Up(rest);
        ui.Expect("number").HasValue(0);
        CollectionAssert.AreEqual(new double[] { 5, 0 }, host.Sent);

        // Neither somebody else's reading nor the first answer, with its own, ends what was set later.
        number.Receive(2, -3);
        ui.Expect("number").HasValue(0);
        host.Answer(0, Outcome.Applied, 3);
        number.Receive(3, 5);
        ui.Expect("number").HasValue(0);
        ui.Expect("status").HasText("waiting");

        // The last answer is ahead of its reading.
        host.Answer(1, Outcome.Applied, 4);
        ui.Expect("number").HasValue(0);
        ui.Expect("status").HasText("waiting");
        number.Receive(4, 0);
        ui.Expect("status").HasText("");

        // Settled: the slider follows the host again, and following it submits nothing.
        number.Receive(5, 7);
        ui.Expect("number").HasValue(7);
        Assert.HasCount(2, host.Sent);
    }

    [TestMethod]
    public void AnswersAndReadingsInAnyOrderKeepTheNewestValueUntilTheHostsHoldsIt()
    {
        // The host applies 5 in version 2, then 8, limited to 6, in version 3.
        foreach (int[] order in Orders([0, 1, 2, 3]))
        {
            var host = new ValueHost();
            PendingValue<double> number = host.Number;
            number.Load(1, 0);
            number.Submit(5);
            number.Submit(8);

            bool answered = false, read = false;
            string path = string.Join(' ', order);
            foreach (int message in order)
            {
                switch (message)
                {
                    case 0:
                        host.Answer(0, Outcome.Applied, 2);
                        break;
                    case 1:
                        host.Answer(1, Outcome.Applied, 3);
                        answered = true;
                        break;
                    case 2:
                        number.Receive(2, 5);
                        break;
                    default:
                        number.Receive(3, 6);
                        read = true;
                        break;
                }

                Assert.AreEqual(answered && read ? 6 : 8, number.Value, path);
            }

            Assert.IsFalse(number.IsWaiting, path);
        }
    }

    [TestMethod]
    [DataRow(Outcome.Rejected, "read only")]
    [DataRow(Outcome.Failed, "stopped part way")]
    [DataRow(Outcome.Unknown, null)]
    public void AValueNotAppliedGivesWayToTheHostsAtOnceAndSaysWhy(Outcome outcome, string? reason)
    {
        var host = new ValueHost();
        host.Number.Load(1, 2);
        using var ui = MountSlider(host.Number);
        ui.SetValue("number", 9);

        host.Answer(0, outcome, reason: reason);
        ui.Expect("number").HasValue(2);
        ui.Expect("status").HasText($"{outcome}: {reason}");
        Assert.HasCount(1, host.Sent);

        ui.SetValue("number", 4);
        ui.Expect("status").HasText("waiting");
        Assert.IsNull(host.Number.Answer);
    }

    [TestMethod]
    public void ALostConnectionTakesDownTheUnsettledValueAndNothingSendsItAgain()
    {
        var host = new ValueHost();
        PendingValue<double> number = host.Number;
        number.Load(4, 2);
        using var ui = MountSlider(number);
        ui.SetValue("number", 8);
        host.Answer(0, Outcome.Applied, 7);
        ui.SetValue("number", 9);

        number.Disconnect();
        number.Receive(5, 8);     // Still queued from the old connection.
        number.Submit(1);         // A program passes by the disabled control.
        ui.Expect("number").HasValue(2).IsDisabled();

        // The second request never arrived, and the host, which started again, counts from the beginning.
        number.Load(1, 3);
        ui.Expect("number").HasValue(3).IsEnabled();
        ui.Expect("status").HasText("waiting");
        host.Answer(1, Outcome.Rejected, reason: "never arrived");
        ui.Expect("number").HasValue(3);
        ui.Expect("status").HasText("Rejected: never arrived");
        Assert.HasCount(2, host.Sent);
    }

    [TestMethod]
    public void ALostRightToReadEmptiesTheValueAndNothingLateBringsItBack()
    {
        var host = new ValueHost();
        PendingValue<double> number = host.Number;
        number.Load(1, 2);
        using var ui = MountSlider(number);
        ui.SetValue("number", 9);
        ui.SetValue("number", 7);
        host.Answer(1, Outcome.Applied, 3, "limited to 6");
        ui.RunUntilIdle();
        Assert.AreEqual("limited to 6", number.Answer?.Reason);

        number.Revoke();
        host.Answer(0, Outcome.Applied, 2);
        number.Receive(3, 6);
        number.Submit(1);
        ui.Expect("number").IsAbsent();
        ui.Expect("status").HasText("");
        Assert.IsFalse(number.HasValue);
        Assert.AreEqual(0, number.Value);
        Assert.IsNull(number.Answer);
        Assert.HasCount(2, host.Sent);

        number.Load(3, 6);
        ui.Expect("number").HasValue(6).IsEnabled();
        ui.Expect("status").HasText("");
    }

    [TestMethod]
    [DataRow(Outcome.Rejected, null)]
    [DataRow(Outcome.Applied, 9L)]
    public void ALateAnswerFromAnEarlierSessionLeavesTheRequestWithTheSameNumberWaiting(Outcome outcome, long? version)
    {
        var host = new ValueHost();
        PendingValue<double> number = host.Number;
        number.Load(8, 2);
        using var ui = MountSlider(number);
        ui.SetValue("number", 9);

        number.Revoke();
        host.StartSession();
        number.Load(1, 3);
        ui.SetValue("number", 4);
        host.Answer(0, outcome, version, "from the earlier one");
        ui.Expect("number").HasValue(4);
        ui.Expect("status").HasText("waiting");
        Assert.IsNull(number.Answer);

        host.Answer(1, Outcome.Rejected, reason: "not now");
        ui.Expect("number").HasValue(3);
        ui.Expect("status").HasText("Rejected: not now");
    }

    [TestMethod]
    public void ARequestAnsweredAtOnceOneThatTakesANewerValueAndOneWithoutAReceiptAllEnd()
    {
        // A host in the same process may publish and answer first.
        PendingValue<int> local = null!;
        local = new PendingValue<int>(value =>
        {
            local.Receive(value, value);
            return new Request(value, Task.FromResult(new Receipt(value, Outcome.Applied, value)));
        });
        local.Load(1, 1);
        local.Submit(2);
        Assert.AreEqual(2, local.Value);
        Assert.IsFalse(local.IsWaiting);

        // A session that still holds the first request may put the newer value in it.
        var completion = new TaskCompletionSource<Receipt>();
        var merged = new PendingValue<int>(_ => new Request(7, completion.Task));
        merged.Load(1, 0);
        merged.Submit(5);
        merged.Submit(6);
        completion.SetResult(new Receipt(7, Outcome.Applied, 2));
        Assert.AreEqual(6, merged.Value);
        merged.Receive(2, 4);
        Assert.AreEqual(4, merged.Value);
        Assert.IsFalse(merged.IsWaiting);

        // A session that closes leaves a request without a receipt.
        var closed = new PendingValue<int>(_ => new Request(8, Task.FromCanceled<Receipt>(new CancellationToken(canceled: true))));
        closed.Load(1, 0);
        closed.Submit(5);
        Assert.AreEqual(0, closed.Value);
        Assert.AreEqual(new Receipt(8, Outcome.Unknown), closed.Answer);
    }

    // ---- A text edited here ----

    [TestMethod]
    [DataRow("applied", true)]
    [DataRow("applied", false)]
    [DataRow("applied, its reading still to come", true)]
    [DataRow("applied, then changed", true)]
    [DataRow("applied, then changed", false)]
    [DataRow("applied, then changed, in one reading", true)]
    [DataRow("applied, then changed, in one reading", false)]
    [DataRow("changed first", true)]
    [DataRow("refused", true)]
    public void WhatIsTypedWhileSavingStaysAndTheNextSaveReplacesNobodysChangeUnseen(string story, bool namesVersion)
    {
        // The person saves "a" and types "b" before the answer. Every order of the host's messages ends the same.
        var rehearsal = new NameHost();
        rehearsal.Name.Load(1, "");
        rehearsal.Name.Text = "a";
        rehearsal.Name.Submit();
        int[] messages = [.. Enumerable.Range(0, Play(story, rehearsal, namesVersion).Count)];

        foreach (int[] order in Orders(messages))
        {
            string path = $"{story}: {string.Join(' ', order)}";
            var host = new NameHost();
            TextDraft name = host.Name;
            name.Load(1, "");
            using var ui = MountField(name);
            ui.Type("name", "a");
            ui.Click("save");
            ui.Type("name", "b");
            ui.Expect("status").HasText("saving");
            ui.Expect("save").IsDisabled();

            List<Action> play = Play(story, host, namesVersion);
            foreach (int message in order)
            {
                play[message]();
                ui.Expect("name").HasText("ab");
            }

            Assert.HasCount(1, host.Sent, path); // Nothing is sent by itself.
            bool changed = host.Text == "c";
            Assert.IsTrue(name.HasChanges, path);
            Assert.AreEqual(changed, name.HasConflict, path);

            ui.Click("save");
            host.Take(1)();
            Assert.AreEqual(changed ? "c" : "ab", host.Text, path);
            name.Receive(host.Version, host.Text);
            ui.Expect("name").HasText("ab");
            ui.Expect("status").HasText(changed ? "now c" : "saved");
            if (!changed)
                continue;

            // Seen, and still wanted.
            ui.Click("keep");
            ui.Click("save");
            host.Take(2)();
            Assert.AreEqual("ab", host.Text, path);
        }
    }

    [TestMethod]
    public void AFieldWithoutChangesFollowsTheHost()
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(1, "One");
        using var ui = MountField(name);
        ui.Audit();
        name.Receive(2, "Two");
        ui.Expect("name").HasText("Two");
        ui.Expect("status").HasText("saved");
        ui.Expect("save").IsDisabled();

        // Changes stay until they are dropped.
        ui.Type("name", "s");
        name.Receive(3, "Three");
        ui.Expect("name").HasText("Twos");
        ui.Expect("status").HasText("now Three");
        ui.Click("discard");
        ui.Expect("name").HasText("Three");
        ui.Expect("status").HasText("saved");
        ui.Type("name", "s");           // Started from the text that was taken.
        ui.Expect("status").HasText("not saved");
        ui.Press(Key.Backspace);
        ui.Focus("elsewhere");
        name.Receive(4, "Four");
        ui.Expect("name").HasText("Four");

        // A version that moved for another reason is nobody's change of the text.
        ui.Type("name", "s");
        name.Receive(5, "Four");
        ui.Expect("status").HasText("not saved");
        ui.Click("save");
        Assert.AreEqual(("Fours", 5L), host.Sent.Single());

        // Applied, though the answer does not say in which version: what was saved stays until the host publishes it.
        host.Answer(0, Outcome.Applied);
        ui.Focus("elsewhere");
        ui.Expect("name").HasText("Fours");
        ui.Expect("status").HasText("saved");
        name.Receive(6, "FOURS");
        ui.Expect("name").HasText("FOURS");
    }

    [TestMethod]
    public void AReadingLeavesTheFieldAPersonIsInAloneWithWhatAnInputMethodIsComposing()
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(1, "one");
        using var ui = MountField(name);
        ui.Click("name");
        ui.Press(Key.End);
        ui.Window.Events.OnCompositionStart();
        ui.Window.Events.OnCompositionUpdate("ni", 2, 0);
        name.Receive(2, "two");
        ui.Expect("name").HasText("oneni");
        ui.Expect("status").HasText("now two");
        ui.Window.Events.OnCompositionEnd();
        ui.Commit("\u4F60");
        ui.Expect("name").HasText("one\u4F60");
        ui.Expect("status").HasText("now two");

        // Back at the text it started from, perhaps on the way to another. Leaving the field ends that.
        ui.Press(Key.Backspace);
        name.Receive(3, "three");
        ui.Expect("name").HasText("one");
        ui.Expect("save").IsDisabled();
        ui.Focus("elsewhere");
        ui.Expect("name").HasText("three");
        ui.Expect("status").HasText("saved");
    }

    [TestMethod]
    public void TheOldTextTypedBackWhileSavingIsAChangeOfWhatWasSaved()
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(1, "one");
        using var ui = MountField(name);
        ui.Type("name", "a");
        ui.Click("save");
        ui.Click("name");
        ui.Press(Key.Backspace);
        ui.Focus("elsewhere");

        Action answer = host.Take(0);
        name.Receive(host.Version, host.Text);
        ui.Expect("name").HasText("one");
        answer();
        ui.Expect("name").HasText("one");
        ui.Expect("status").HasText("not saved");
        ui.Click("save");
        Assert.AreEqual(("one", 2L), host.Sent[1]);
    }

    [TestMethod]
    [DataRow(Outcome.Failed, 6L)]
    [DataRow(Outcome.Unknown, 6L)]
    [DataRow(Outcome.Unknown, 1L)]      // The host started again, and counts from the beginning.
    public void ASaveThatFailedOrIsUnknownKeepsTheDraftAndDoesNotTakeTheHostsTextForItsOwn(Outcome outcome, long version)
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(4, "one");
        using var ui = MountField(name);
        name.Disconnect();
        ui.Type("name", "a");
        ui.Expect("save").IsDisabled();
        name.Load(5, "one");
        ui.Click("save");
        name.Disconnect();
        ui.Type("name", "b");
        ui.Expect("status").HasText("saving");

        name.Load(version, "onea");
        host.Answer(0, outcome);
        ui.Expect("name").HasText("oneab");
        ui.Expect("status").HasText("now onea");
        Assert.AreEqual(outcome, name.Answer?.Outcome);
        Assert.HasCount(1, host.Sent);

        ui.Click("save");
        Assert.IsLessThan(version, host.Sent[1].Version);
    }

    [TestMethod]
    public void ALostRightToReadEmptiesTheFieldWithItsDraftAndNothingLateBringsItBack()
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(1, "secret");
        using var ui = MountField(name);
        ui.Type("name", "s");
        ui.Click("save");

        name.Revoke();
        host.Answer(0, Outcome.Applied, 2);
        name.Receive(2, "secrets");
        name.Text = "typed by a program";
        ui.Expect("name").HasText("").IsDisabled();
        ui.Expect("status").HasText("saved");
        Assert.AreEqual("", name.Latest);
        Assert.IsNull(name.Answer);

        name.Load(3, "plan");
        ui.Expect("name").HasText("plan").IsEnabled();
    }

    [TestMethod]
    [DataRow(Outcome.Rejected, null)]
    [DataRow(Outcome.Applied, 9L)]
    public void ALateAnswerFromAnEarlierSessionLeavesTheSaveWithTheSameNumberWaiting(Outcome outcome, long? version)
    {
        var host = new NameHost();
        TextDraft name = host.Name;
        name.Load(8, "one");
        using var ui = MountField(name);
        ui.Type("name", "a");
        ui.Click("save");

        name.Revoke();
        host.StartSession();
        name.Load(1, "two");
        ui.Type("name", "b");
        ui.Click("save");
        host.Answer(0, outcome, version, "from the earlier one");
        ui.Expect("status").HasText("saving");
        Assert.IsNull(name.Answer);

        host.Answer(1, Outcome.Rejected, reason: "not now");
        ui.Expect("name").HasText("twob");
        ui.Expect("status").HasText("not saved");
        Assert.AreEqual("not now", name.Answer?.Reason);
    }

    // ---- The interface ----

    // The thumb is 18 px wide in the layout, which leaves a pixel for each of the 200 values.
    private static UITest MountSlider(PendingValue<double> number) => UITest.Mount(() => Column(
        Show(() => number.HasValue, () =>
            Slider(() => number.Value, number.Submit, -100, 100)
                .Width(218).Enabled(() => number.CanSubmit).AccessibleName("Number").TestId("number")),
        Text(() => number.IsWaiting ? "waiting"
            : number.Answer is { } answer && answer.Outcome != Outcome.Applied ? $"{answer.Outcome}: {answer.Reason}" : "").TestId("status")));

    private static UITest MountField(TextDraft name) => UITest.Mount(() => Column(
        TextField(() => name.Text, text => name.Text = text)
            .OnFocusChanged(focused => name.IsEditing = focused)
            .Width(200).Enabled(() => name.HasValue).AccessibleName("Name").TestId("name"),
        Button("Save", name.Submit).Enabled(() => name.CanSubmit).TestId("save"),
        Button("Keep mine", name.Rebase).Enabled(() => name.HasConflict).TestId("keep"),
        Button("Show the latest", name.Discard).Enabled(() => name.HasChanges).TestId("discard"),
        TextField().AccessibleName("Elsewhere").TestId("elsewhere"),
        Text(() => name.IsWaiting ? "saving" : name.HasConflict ? $"now {name.Latest}" : name.HasChanges ? "not saved" : "saved").TestId("status")));

    // ---- The host ----

    // What the host does with the first save, and the messages it sends about it.
    private static List<Action> Play(string story, NameHost host, bool namesVersion)
    {
        List<Action> messages = [];
        if (story == "refused")
            return [() => host.Answer(0, Outcome.Rejected, reason: "not now")];
        if (story == "changed first")
            Change();
        messages.Add(host.Take(0, namesVersion));
        if (story is "applied" or "applied, then changed")
            Read();
        if (story.StartsWith("applied, then changed", StringComparison.Ordinal))
            Change();
        return messages;

        void Change()
        {
            host.Change("c");
            Read();
        }

        void Read()
        {
            (long version, string text) = (host.Version, host.Text);
            messages.Add(() => host.Name.Receive(version, text));
        }
    }

    private static IEnumerable<int[]> Orders(int[] items)
    {
        if (items.Length == 0)
            yield return [];
        foreach (int item in items)
        {
            foreach (int[] rest in Orders([.. items.Where(other => other != item)]))
                yield return [item, .. rest];
        }
    }

    private abstract class RequestHost<T>
    {
        private readonly List<(long Number, TaskCompletionSource<Receipt> Answer)> _requests = [];
        private long _number;

        public List<T> Sent { get; } = [];

        /// <summary>Sends as another session from now on, which numbers its requests from 1 again.</summary>
        public void StartSession() => _number = 0;

        public void Answer(int request, Outcome outcome, long? version = null, string? reason = null)
        {
            (long number, TaskCompletionSource<Receipt> answer) = _requests[request];
            answer.SetResult(new Receipt(number, outcome, version, reason));
        }

        protected Request Send(T sent)
        {
            Sent.Add(sent);
            _requests.Add((++_number, new TaskCompletionSource<Receipt>()));
            return new Request(_number, _requests[^1].Answer.Task);
        }
    }

    private sealed class ValueHost : RequestHost<double>
    {
        public ValueHost() => Number = new PendingValue<double>(Send);

        public PendingValue<double> Number { get; }
    }

    /// <summary>Holds one text and refuses a save that was started from another version than it has.</summary>
    private sealed class NameHost : RequestHost<(string Text, long Version)>
    {
        public NameHost() => Name = new TextDraft((text, version) => Send((text, version)));

        public TextDraft Name { get; }

        public long Version { get; private set; } = 1;

        public string Text { get; private set; } = "";

        public void Change(string text) => (Version, Text) = (Version + 1, text);

        /// <summary>Decides on a save now; the result delivers the answer.</summary>
        public Action Take(int request, bool namesVersion = true)
        {
            (string text, long started) = Sent[request];
            if (started != Version)
                return () => Answer(request, Outcome.Rejected, reason: "changed");
            Change(text);
            long? version = namesVersion ? Version : null;
            return () => Answer(request, Outcome.Applied, version);
        }
    }
}
