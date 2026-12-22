using System.Diagnostics;
using System.Text;
using Fuju;

namespace Fuju.Collaboration;

// Work that calls the application runs in turns, one at a time and in the order it came, without holding the lock. A turn
// that comes up while another runs waits, also when it comes from inside it: through a function that calls the host, or a
// nested event loop.
public sealed partial class Host
{
    private readonly Queue<Action> _turns = new();
    private readonly SynchronizationContext? _context;
    private readonly int _thread;
    private bool _scheduled;
    private bool _inTurn;
    private bool _refreshing;
    private TaskCompletionSource? _idle;

    // Without a context any thread will do. A context's own thread is told by its number, since a context can have several
    // objects for one thread.
    private bool CanRunHere => _context is null || Environment.CurrentManagedThreadId == _thread;

    // Runs a turn now if nothing else runs, and otherwise after what came before it.
    private void Enter(Action turn)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _turns.Enqueue(turn);
            if (_scheduled)
                return;
            _scheduled = true;
        }
        if (CanRunHere && !_gate.IsHeldByCurrentThread)
            Drain();
        else
            Schedule();
    }

    private void Schedule()
    {
        if (_context is null)
            ThreadPool.UnsafeQueueUserWorkItem(static host => host.Drain(), this, preferLocal: false);
        else
            _context.Post(static host => ((Host)host!).Drain(), this);
    }

    // Runs the turns that wait now. Later ones are scheduled anew, so that a busy host leaves its thread to others.
    private void Drain()
    {
        int left;
        lock (_gate)
            left = _turns.Count;
        while (true)
        {
            Action turn;
            lock (_gate)
            {
                if (_disposed || _turns.Count == 0)
                {
                    _scheduled = false;
                    return;
                }
                if (left-- == 0)
                    break;
                turn = _turns.Dequeue();
                _inTurn = true;
            }
            try
            {
                turn();
            }
            catch (Exception exception)
            {
                Report(exception);
            }
            finally
            {
                lock (_gate)
                {
                    _inTurn = false;
                    _idle?.TrySetResult();
                }
            }
        }
        Schedule();
    }

    // Tells the application what went wrong. Never throws, and is not called inside the lock.
    private void Report(Exception exception)
    {
        bool told = false;
        foreach (Action<Exception> handler in Delegate.EnumerateInvocationList(Faulted))
        {
            try
            {
                handler(exception);
                told = true;
            }
            catch (Exception second)
            {
                WriteTrace(second);
            }
        }
        if (!told)
            WriteTrace(exception);
    }

    // For when nobody listens. The text of an exception can quote what a participant sent, so only its type and where it was
    // thrown are written. One that was never thrown is the host's own, and its text quotes nothing.
    private static void WriteTrace(Exception exception)
    {
        try
        {
            var text = new StringBuilder("Fuju.Collaboration.Host: ");
            if (exception.StackTrace is null)
            {
                text.Append(exception.Message);
            }
            else
            {
                for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
                    text.Append(cause.GetType()).AppendLine().AppendLine(cause.StackTrace);
            }
            Trace.WriteLine(text.ToString());
        }
        catch (Exception)
        {
            // A listener of the application's failed as well: there is no one left to tell.
        }
    }

    // A function that cannot answer does not permit.
    private bool Permits(Func<string, bool> permission, string participant)
    {
        try
        {
            return permission(participant);
        }
        catch (Exception exception)
        {
            Report(exception);
            return false;
        }
    }

    // The thread is what counts here too: outside a view, Fuju's UI thread need not have a context installed.
    internal IDisposable Observe(Topic topic, Action read)
    {
        if (_context is null || !CanRunHere)
        {
            throw new InvalidOperationException("Observe is called on the UI thread that the host was created on, which notices the " +
                "changes. On a server, or wherever else the host has no such thread, call Refresh after each change instead.");
        }
        var observation = new Observation(this, topic, read);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(topic.Closed, topic);
            topic.Observations.Add(observation);
        }
        observation.Start();
        return observation;
    }

    // Reads for the sake of what it reads, and has the object refreshed when that changes. State belongs to the UI thread, and
    // so does letting go of it. The object may be closed on another.
    internal sealed class Observation(Host host, Topic topic, Action read) : IDisposable
    {
        // A root, so that it does not end with the view that happens to be built when it starts.
        private readonly Scope _scope = new(null);

        public void Start() => _scope.Run(() => Effect.Start(Follow));

        private void Follow()
        {
            if (topic.Closed)
                return;
            try
            {
                read();
            }
            catch (Exception)
            {
                // The refresh reads it again, and reports it.
            }

            // Not from here: other turns may wait before this one, and what they do is neither read nor owned by the effect.
            host._context!.Post(static observation => ((Observation)observation!).Refresh(), this);
        }

        private void Refresh()
        {
            if (!_scope.IsDisposed)
                host.Renew(topic);
        }

        public void Dispose()
        {
            lock (host._gate)
                topic.Observations.Remove(this);
            End();
        }

        public void End()
        {
            if (host.CanRunHere)
                _scope.Dispose();
            else
                host._context!.Post(static scope => ((Scope)scope!).Dispose(), _scope);
        }
    }
}
