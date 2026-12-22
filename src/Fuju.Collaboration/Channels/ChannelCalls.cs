namespace Fuju.Collaboration;

// The calls into the application for one subscription: messages handled, and its own link opened and used. None begins
// after the end, and what follows the end waits for the calls under way. No lock is held while they run, so a call may
// end its own subscription, or wait for a thread that is ending it.
internal sealed class ChannelCalls
{
    private readonly Lock _gate = new();
    private int _running;
    private ChannelEnd _end;

    internal ChannelEnd End
    {
        get { lock (_gate) return _end; }
    }

    internal bool TryBegin()
    {
        lock (_gate)
        {
            if (_end != ChannelEnd.None) return false;
            _running++;
            return true;
        }
    }

    // True for the last call of a subscription that has ended: what follows the end is the caller's to do.
    internal bool Complete()
    {
        lock (_gate) return --_running == 0 && _end != ChannelEnd.None;
    }

    // False when it had ended before. quiet: no call is under way, so what follows the end is the caller's to do.
    internal bool TryEnd(ChannelEnd reason, out bool quiet)
    {
        lock (_gate)
        {
            quiet = false;
            if (_end != ChannelEnd.None) return false;
            _end = reason;
            quiet = _running == 0;
            return true;
        }
    }

    // Stops an end of the application's own link, never on the calling thread: it may hold a lock, or be the one the
    // link waits for.
    internal static void Stop(IAsyncDisposable? end, TaskCompletionSource stopped)
    {
        if (end is null)
        {
            stopped.TrySetResult();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await end.DisposeAsync().ConfigureAwait(false);
                stopped.TrySetResult();
            }
            catch (Exception exception)
            {
                stopped.TrySetException(exception);
            }
        });
    }
}
