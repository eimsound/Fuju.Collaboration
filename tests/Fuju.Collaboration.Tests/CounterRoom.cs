using System.Runtime.CompilerServices;

namespace Fuju.Collaboration.Tests;

/// <summary>
/// One integer at a host, the people who add to it, and a wire to each of them that a test can hold, break and play back.
/// A test waits for what it expects and never for a length of time: the limit only ends one that would otherwise hang.
/// </summary>
internal sealed class CounterRoom : IAsyncDisposable
{
    public const string Contract = "counter/1";
    public const string Target = "count";
    public const string Add = "add";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly ICodec<int> _codec;
    private readonly List<Person> _people = [];
    private readonly Log<Exception> _faults = new();
    private bool _expectsFaults;
    private Exception? _thrown;
    private TaskCompletionSource _next = NewSignal();

    public CounterRoom(int capacity = 256, int history = 256, ICodec<int>? codec = null)
    {
        _codec = codec ?? Codecs.Int32;
        Rule = AddUp;
        Host = new Host(Contract, capacity, history);
        Host.Faulted += fault =>
        {
            if (!ReferenceEquals(fault, _thrown))
                _faults.Add(fault);
        };
        Number = Host.Expose(Target, _codec, () => Value, who => CanRead(who))
            .On(Add, Codecs.Int32, who => CanAdd(who), (by, amount) =>
            {
                Ran.Add(by);
                try
                {
                    return Rule(by, amount);
                }
                catch (Exception exception)
                {
                    _thrown = exception;
                    throw;
                }
                finally
                {
                    Pulse();
                }
            });
    }

    public Host Host { get; }

    public Publication<int> Number { get; }

    public int Value { get; set; }

    /// <summary>Every operation the application was given to run, in order.</summary>
    public Log<Invocation> Ran { get; } = new();

    public Func<string, bool> CanRead { get; set; } = _ => true;

    public Func<string, bool> CanAdd { get; set; } = _ => true;

    /// <summary>What the application does about a press; <see cref="AddUp"/> unless a test says otherwise.</summary>
    public Func<Invocation, int, Decision> Rule { get; set; }

    public Decision AddUp(Invocation by, int amount)
    {
        Value += amount;
        return Decision.Done;
    }

    /// <summary>The number changes without anyone having asked, as a knob on a device would change it.</summary>
    public void Turn(int value)
    {
        Value = value;
        Number.Refresh();
    }

    public async Task<Person> JoinAsync(string name, int capacity = 64, int maxMessageBytes = 1024 * 1024)
    {
        var wire = new Wire(this, capacity, maxMessageBytes);
        Task<Session> joining = Session.JoinAsync(wire.Guest, Contract);
        await Soon(Task.WhenAll(Host.AcceptAsync(wire.Host, name), joining));
        return Seat(await joining, wire);
    }

    public async Task<Person> JoinLocalAsync(string name) => Seat(await Soon(Host.JoinLocalAsync(name)), wire: null);

    /// <summary>Has someone who joined come back over a new wire.</summary>
    public async Task ReturnAsync(Person person, int maxMessageBytes = 1024 * 1024)
    {
        var wire = new Wire(this, maxMessageBytes: maxMessageBytes);
        person.Wire = wire;
        Task returning = person.Session.ReconnectAsync(wire.Guest);
        await Soon(Task.WhenAll(Host.AcceptAsync(wire.Host, person.Session.Participant), returning));
    }

    /// <summary>Has someone try to enter under a name. The test fails unless they are told no.</summary>
    public async Task RefuseAsync(string name, Func<IConnection, Task> enter)
    {
        var wire = new Wire(this);
        Task accepting = Host.AcceptAsync(wire.Host, name), entering = enter(wire.Guest);
        await Soon(Task.WhenAny(entering), "an answer to whoever asked to enter");
        Assert.IsTrue(entering.IsFaulted, $"Someone else entered as {name}.");
        await Soon(Task.WhenAny(accepting), "the host to be done with whoever it refused");
    }

    /// <summary>The record of an operation as everyone who may know of it gets it. The version of the number that the
    /// operation found is for the application at the host alone, which must have been given one.</summary>
    public static OperationRecord RecordOf(Invocation by, Outcome outcome)
    {
        Assert.IsGreaterThan(0, by.Version);
        return new OperationRecord(by with { Version = 0 }, outcome);
    }

    /// <summary>The exceptions the host meets, for a test that brings some about and looks at them itself.</summary>
    public Log<Exception> ExpectFaults()
    {
        _expectsFaults = true;
        return _faults;
    }

    /// <summary>Waits until something that others bring about is so.</summary>
    public async Task Until(Func<bool> reached, [CallerArgumentExpression(nameof(reached))] string what = "")
    {
        while (true)
        {
            Task next = Volatile.Read(ref _next).Task; // Taken before looking, so that nothing in between is missed.
            if (reached())
                return;
            await Soon(next, what);
        }
    }

    public static async Task<T> Soon<T>(Task<T> task, [CallerArgumentExpression(nameof(task))] string what = "")
    {
        await Soon((Task)task, what);
        return await task;
    }

    public static async Task Soon(Task task, [CallerArgumentExpression(nameof(task))] string what = "")
    {
        try
        {
            await task.WaitAsync(Limit);
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            Assert.Fail($"Waited in vain for {what}");
        }
    }

    /// <summary>Ends the room. The test fails if the host met an exception that it did not expect and its own rule did not
    /// throw: the host goes on after one, and what went wrong may not show.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (Person person in _people)
            await person.Session.DisposeAsync();
        await Host.DisposeAsync();
        if (!_expectsFaults && _faults.Items is [var fault, ..])
            throw new AssertFailedException("The host met an exception of its own.", fault);
    }

    private Person Seat(Session session, Wire? wire)
    {
        var person = new Person(this, session, wire);
        _people.Add(person);
        return person;
    }

    /// <summary>Has those who wait in <see cref="Until"/> look again.</summary>
    public void Pulse() => Interlocked.Exchange(ref _next, NewSignal()).SetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One participant: what they press, and everything that reaches them.</summary>
    public sealed class Person
    {
        private Wire? _wire;

        public Person(CounterRoom room, Session session, Wire? wire)
        {
            _wire = wire;
            Session = session;
            session.Recorded += record => Keep(Records, record);
            session.Completed += receipt => Keep(Receipts, receipt);
            session.Disconnected += () => Keep(Losses, _wire);
            Count = session.Watch(Target, room._codec);
            Count.Changed += Look;
            Look();

            void Look()
            {
                int? now = Count.Available ? Count.Value : null;
                if (Shown.Items is not [.., var last] || last != now)
                    Keep(Shown, now);
            }

            void Keep<T>(Log<T> log, T item)
            {
                log.Add(item);
                room.Pulse();
            }
        }

        public Session Session { get; }

        public Reading<int> Count { get; }

        /// <summary>The wire this person is on. The person at the host has none.</summary>
        public Wire Wire
        {
            get => _wire ?? throw new InvalidOperationException("The person at the host has no wire.");
            set => _wire = value;
        }

        public Log<OperationRecord> Records { get; } = new();

        public Log<Receipt> Receipts { get; } = new();

        /// <summary>The numbers this person's screen has shown, one after another; null while there was nothing to see.</summary>
        public Log<int?> Shown { get; } = new();

        /// <summary>The wire this person was on each time they were told that the connection was lost.</summary>
        public Log<Wire?> Losses { get; } = new();

        public bool Sees(int? number) => Shown.Items[^1] == number;

        public Request Press(int amount = 1) => Session.Send(Target, Add, Codecs.Int32, amount);
    }

    /// <summary>What happened, in order. Written from any thread; what was read stays as it was.</summary>
    public sealed class Log<T>
    {
        private readonly Lock _writing = new();
        private T[] _items = [];

        public T[] Items => Volatile.Read(ref _items);

        public void Add(T item)
        {
            lock (_writing)
                Volatile.Write(ref _items, [.. _items, item]);
        }
    }

    /// <summary>
    /// The network between a person and the host: a real connection to each, with the test in the middle. What passes is
    /// only bytes to it, whole messages in order.
    /// </summary>
    public sealed class Wire
    {
        private readonly IConnection _guestSide;
        private readonly IConnection _hostSide;

        public Wire(CounterRoom room, int capacity = 64, int maxMessageBytes = 1024 * 1024)
        {
            (Guest, _guestSide) = Connections.Pair(capacity, maxMessageBytes);
            (Host, _hostSide) = Connections.Pair(capacity, maxMessageBytes);
            ToHost = new Way(room, _guestSide, _hostSide);
            ToGuest = new Way(room, _hostSide, _guestSide);
        }

        public IConnection Guest { get; }

        public IConnection Host { get; }

        public Way ToHost { get; }

        public Way ToGuest { get; }

        /// <summary>Breaks the wire. What it was holding is lost.</summary>
        public async Task CutAsync()
        {
            ToHost.Lose();
            ToGuest.Lose();
            await _guestSide.DisposeAsync();
            await _hostSide.DisposeAsync();
        }
    }

    /// <summary>One direction of a wire.</summary>
    public sealed class Way
    {
        private readonly CounterRoom _room;
        private readonly IConnection _from;
        private readonly IConnection _to;
        private readonly SemaphoreSlim _sending = new(1, 1);
        private TaskCompletionSource _open = NewSignal();

        public Way(CounterRoom room, IConnection from, IConnection to)
        {
            (_room, _from, _to) = (room, from, to);
            _open.SetResult();
            Ended = Task.Run(CarryAsync);
        }

        /// <summary>Every message that has set out, whether or not it arrived.</summary>
        public Log<byte[]> Seen { get; } = new();

        /// <summary>Ends when the one who sends this way has closed the connection, or the wire was cut.</summary>
        public Task Ended { get; }

        /// <summary>From here on messages set out and do not arrive.</summary>
        public void Hold() => _open = NewSignal();

        /// <summary>What was held arrives, and what follows it.</summary>
        public void Release() => _open.TrySetResult();

        /// <summary>What is held will never arrive.</summary>
        public void Lose() => _open.TrySetCanceled();

        /// <summary>Delivers a message, for a copy of one that has passed before.</summary>
        public async Task SendAsync(byte[] message)
        {
            await _sending.WaitAsync();
            try
            {
                await _to.SendAsync(message);
            }
            finally
            {
                _sending.Release();
            }
        }

        // Goes on when a message cannot be delivered, so that it ends for one reason only: the sender has closed.
        private async Task CarryAsync()
        {
            while (await NextAsync() is { } message)
            {
                Seen.Add(message);
                _room.Pulse();
                try
                {
                    await _open.Task;
                    await SendAsync(message);
                }
                catch (Exception)
                {
                    // The other side has gone, or the wire was cut with this message on it: the message is lost.
                }
            }
            await _to.DisposeAsync();
        }

        private async Task<byte[]?> NextAsync()
        {
            try
            {
                return (await _from.ReceiveAsync())?.ToArray();
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
}
