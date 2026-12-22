using System.Text.Json.Serialization;
using Fuju.Fluent;
using Fuju.Testing;
using static Fuju.Fluent.FluentUI;
using static Fuju.UI;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// One drag of Fuju's own slider is one edit in the host application's history. The slider says where a drag starts and
/// ends and what is a step, the host says who asked and with which request, and the application makes its history of that.
/// </summary>
[TestClass]
public sealed partial class EditingTests
{
    private static readonly ICodec<Setting> Settings = Codecs.Json(EditShapes.Default.Setting, "setting/1");

    [TestMethod]
    public void ADragIsOneEditAndTakesInNoOther()
    {
        using var room = new Room();
        UITest ui = room.Ui;
        room.Press();
        room.Move(3);
        room.Until("first", 3);

        // In the middle of Ada's drag Ben, a program without a window, edits the same count. Each session counts its own
        // requests, so both edits have the number 1.
        long number = room.Ben.Send("first", "begin", Codecs.Int32, 0).Number;
        room.Ben.Send("first", "set", Settings, new Setting(number, 4));
        ui.Await(room.Ben.Send("first", "end", Codecs.Int64, number).Completion);

        // Ada steps the other count as well. A value for that one cannot join the drag of the first.
        ui.Focus("second");
        ui.Press(Key.ArrowRight);
        room.Until("second", 1);
        Request mistaken = room.Ada.Send("second", "set", Settings, new Setting(number, 9));
        Assert.AreEqual(Outcome.Rejected, ui.Await(mistaken.Completion).Outcome);
        room.Move(6);
        room.Release();
        room.Until("first", 6);

        // Each step is an edit by itself, and so is a value set with a key.
        ui.Focus("first");
        ui.Press(Key.ArrowRight);
        ui.Press(Key.ArrowRight);
        ui.Press(Key.End);
        room.Until("first", 10);
        CollectionAssert.AreEqual(
            new[]
            {
                ("ada", 1L, "begin first", 5), ("ben", 1L, "begin first", 1), ("ada", 3L, "step second", 1),
                ("ada", 7L, "step first", 1), ("ada", 8L, "step first", 1), ("ada", 9L, "set first", 2),
            },
            room.History);

        // The whole drag goes at once, and what Ben did in the middle of it stays.
        foreach (int left in (int[])[8, 7, 6, 1])
            Assert.AreEqual((Outcome.Applied, left), (room.Undo(), room.Count("first")));
        Assert.AreEqual(1, room.Count("second"));
        ui.Expect("first").HasValue(1);

        // A press that moves nothing starts and ends a drag too. It leaves nothing to undo.
        ui.Click(ui.FindByTestId<SliderNode>("first").Thumb);
        Assert.AreEqual(Outcome.Rejected, room.Undo());
    }

    [TestMethod]
    [DataRow("pointer")]
    [DataRow("connection")]
    public void ADragCutShortIsOneEditAsWell(string lost)
    {
        using var room = new Room();
        room.Press();
        room.Move(3);
        room.Move(4);
        room.Until("first", 4);
        Assert.AreEqual(Outcome.Rejected, room.Undo(), "The drag is still under way.");

        if (lost == "pointer")
            room.Ui.Host.CancelPress(); // As a dialog that opens over the window does.
        else
            room.Reconnect();
        room.Ui.Expect("first").HasValue(4).IsEnabled();

        // The pointer is still down and goes on. What it sets is part of no edit any more, nor of one Ada has begun since.
        long next = room.Ada.Send("first", "begin", Codecs.Int32, 0).Number;
        room.Move(6);
        room.Release();
        Request end = room.Ada.Send("first", "end", Codecs.Int64, next);
        Assert.AreEqual(Outcome.Applied, room.Ui.Await(end.Completion).Outcome);
        CollectionAssert.AreEqual(new[] { ("ada", 1L, "begin first", 4) }, room.History);
        Assert.AreEqual((Outcome.Applied, 0), (room.Undo(), room.Count("first")));
        room.Ui.Expect("first").HasValue(0);
    }

    /// <summary>A value to set, and the number of the request that began the drag it is part of, or 0 outside one.</summary>
    private sealed record Setting(long Drag, int Value);

    [JsonSerializable(typeof(Setting))]
    private sealed partial class EditShapes : JsonSerializerContext;

    /// <summary>What is undone at once: a drag, a step, or a value set by itself. The request it began with names it.</summary>
    private sealed class Edit(Invocation first)
    {
        public string By => first.Actor;

        public long Number => first.Number;

        public string Target => first.Target;

        public string Action => first.Action;

        public int Change { get; set; }

        public bool IsOpen { get; set; }
    }

    /// <summary>The host application, with two counts and one history. Ada's window has a slider for each count.</summary>
    private sealed class Room : IDisposable
    {
        private const string Contract = "editing/1";
        private const string Over = "That drag is over.";

        private readonly Dictionary<string, int> _counts = [];
        private readonly List<Edit> _history = [];
        private readonly Signal<bool> _isJoined = new(false);
        private Host _host = null!;
        private IConnection _wire = null!;
        private Action? _connected; // Called when Ada is connected, at first and again.
        private Point _pointer;

        public Room()
        {
            Task accepting = null!;
            Task<Session> adas = null!, bens = null!;

            // Made by the window's content, the host and both sessions work on the UI thread.
            Ui = UITest.Mount(() =>
            {
                _host = new Host(Contract);
                _host.Disconnected += who => _history.FindAll(edit => edit.IsOpen && edit.By == who).ForEach(End);
                Share("first");
                Share("second");
                (_wire, IConnection far) = Connections.Pair();
                accepting = _host.AcceptAsync(far, "ada");
                adas = Session.JoinAsync(_wire, Contract);
                bens = _host.JoinLocalAsync("ben");
                return Show(() => _isJoined.Value, () => Column(CountSlider("first"), CountSlider("second")));
            });
            Ada = Ui.Await(adas);
            Ben = Ui.Await(bens);
            Ui.Await(accepting);
            _isJoined.Value = true;
            Ui.RunUntilIdle();
            _connected!();
        }

        public UITest Ui { get; }

        public Session Ada { get; }

        public Session Ben { get; }

        public (string By, long Number, string First, int Change)[] History =>
            [.. _history.Select(edit => (edit.By, edit.Number, $"{edit.Action} {edit.Target}", edit.Change))];

        public int Count(string target) => _counts[target];

        public void Until(string target, int count) => Ui.RunUntil(() => _counts[target] == count);

        /// <summary>Asks for Ada to undo the latest edit of the first count that is Ada's.</summary>
        public Outcome Undo() => Ui.Await(Ada.Send("first", "undo", Codecs.Int32, 0).Completion).Outcome;

        /// <summary>Presses the thumb of the first slider, at 0.</summary>
        public void Press()
        {
            Move(0);
            Ui.Window.Down(_pointer);
        }

        /// <summary>Moves the pointer to a value of the first slider: 20 px for each step, beside the thumb's 18.</summary>
        public void Move(int value)
        {
            Ui.RunUntilIdle();
            Rect slider = UITest.BoundsOf(Ui.FindByTestId("first"));
            _pointer = new Point(slider.X + 9 + (20 * value), slider.Y + (slider.Height / 2));
            Ui.Window.Move(_pointer);
        }

        public void Release() => Ui.Window.Up(_pointer);

        /// <summary>Cuts Ada's connection, waits until both ends know, and has Ada come back over a new one.</summary>
        public void Reconnect()
        {
            Ui.Await(_wire.DisposeAsync().AsTask());
            Ui.RunUntil(() => !Ada.IsConnected && !_history.Exists(edit => edit.IsOpen));
            (_wire, IConnection far) = Connections.Pair();
            Task accepting = _host.AcceptAsync(far, "ada");
            Ui.Await(Ada.ReconnectAsync(_wire));
            Ui.Await(accepting);
            _connected!();
        }

        public void Dispose()
        {
            Ui.Await(Ada.DisposeAsync().AsTask());
            Ui.Await(Ben.DisposeAsync().AsTask());
            Ui.Await(_host.DisposeAsync().AsTask());
            Ui.Dispose();
        }

        // ---- Ada's window ----

        private Node CountSlider(string target)
        {
            // Kept when the connection goes: what the same drag still sets then names an edit that the host has ended.
            long drag = 0;
            var count = new PendingValue<double>(value => Ada.Send(target, "set", Settings, new Setting(drag, (int)value)));
            Reading<int> reading = Ada.Watch(target, Codecs.Int32);
            reading.Changed += Follow;
            _connected += Follow; // A reading that is still the same after a reconnection reports no change.
            Ada.Disconnected += count.Disconnect;

            return Slider(() => count.Value, count.Submit, 0, 10)
                .OnStep(amount => Ada.Send(target, "step", Codecs.Int32, (int)amount))
                .OnDrag(e =>
                {
                    if (e.Phase == DragPhase.Started)
                    {
                        drag = Ada.Send(target, "begin", Codecs.Int32, 0).Number;
                    }
                    else if (e.Phase is DragPhase.Ended or DragPhase.Cancelled)
                    {
                        Ada.Send(target, "end", Codecs.Int64, drag);
                        drag = 0;
                    }
                })
                .Width(218).Enabled(() => count.CanSubmit).AccessibleName(target).TestId(target);

            void Follow()
            {
                if (!reading.TryRead(out int value, out long version))
                    return;
                if (count.CanSubmit)
                    count.Receive(version, value);
                else
                    count.Load(version, value);
            }
        }

        // ---- The host application ----

        private void Share(string target)
        {
            _counts.Add(target, 0);
            _host.Expose(target, Codecs.Int32, () => _counts[target], _ => true)
                .On("step", Codecs.Int32, _ => true, (call, amount) =>
                    Change(Begin(call, isOpen: false), _counts[target] + amount))
                .On("begin", Codecs.Int32, _ => true, (call, _) =>
                {
                    Begin(call, isOpen: true);
                    return Decision.Done;
                })
                .On("set", Settings, _ => true, (call, setting) =>
                    setting.Drag == 0 ? Change(Begin(call, isOpen: false), setting.Value)
                    : Open(call, setting.Drag) is { } drag ? Change(drag, setting.Value)
                    : Decision.Reject(Over))
                .On("end", Codecs.Int64, _ => true, (call, number) =>
                {
                    if (Open(call, number) is not { } drag)
                        return Decision.Reject(Over);
                    End(drag);
                    return Decision.Done;
                })
                .On("undo", Codecs.Int32, _ => true, (call, _) =>
                {
                    Edit? latest = _history.FindLast(edit => edit.By == call.Actor && edit.Target == target);
                    if (latest is not { IsOpen: false })
                        return Decision.Reject("Nothing of yours can be undone now.");
                    _counts[target] -= latest.Change; // What others did since stays.
                    _history.Remove(latest);
                    return Decision.Done;
                });
        }

        private Edit Begin(Invocation call, bool isOpen)
        {
            var edit = new Edit(call) { IsOpen = isOpen };
            _history.Add(edit);
            return edit;
        }

        // The number alone does not name a drag: every session counts its own requests.
        private Edit? Open(Invocation call, long number) => _history.Find(edit =>
            edit.IsOpen && edit.By == call.Actor && edit.Number == number && edit.Target == call.Target);

        private Decision Change(Edit edit, int count)
        {
            edit.Change += count - _counts[edit.Target];
            _counts[edit.Target] = count;
            return Decision.Done;
        }

        private void End(Edit edit)
        {
            edit.IsOpen = false;
            if (edit.Change == 0)
                _history.Remove(edit);
        }
    }
}
