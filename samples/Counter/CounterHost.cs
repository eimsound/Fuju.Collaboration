using Fuju.Collaboration;

namespace CounterSample;

/// <summary>
/// The host's side: it keeps the one number and carries out what the people who joined ask for. Only the application
/// that hosts has this file; a guest needs the contract and the view.
/// </summary>
public sealed class CounterHost : IAsyncDisposable
{
    private readonly Host _host = new(CounterContract.Name);
    private int _count;

    /// <summary>Starts at zero. Create it on the UI thread: requests are then carried out there, one after another.</summary>
    public CounterHost() =>
        _host.Expose(CounterContract.Count, Codecs.Int32, () => _count, canRead: _ => true)
            .On(CounterContract.Add, Codecs.Int32, canInvoke: _ => true, Add);

    /// <summary>Joins the person at this application.</summary>
    public Task<Session> JoinLocalAsync(string participant, CancellationToken cancellationToken = default) =>
        _host.JoinLocalAsync(participant, cancellationToken);

    /// <summary>Lets the person at the other end of a connection join, under the identity the application has verified.</summary>
    public Task AcceptAsync(IConnection connection, string participant, CancellationToken cancellationToken = default) =>
        _host.AcceptAsync(connection, participant, cancellationToken);

    /// <summary>Ends every session.</summary>
    public ValueTask DisposeAsync() => _host.DisposeAsync();

    // The amount comes from another application, so the host checks it, whatever the button there sends.
    private Decision Add(Invocation invocation, int amount)
    {
        if (amount != 1)
            return Decision.Reject("The number goes up by one at a time.");
        if (_count == int.MaxValue)
            return Decision.Reject("The number cannot go any higher.");
        _count++;
        return Decision.Done;
    }
}
