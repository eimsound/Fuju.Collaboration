using Fuju;

namespace Fuju.Collaboration;

/// <summary>
/// One object the host shares under a name: its current reading, and the operations a participant may ask for. The host
/// makes it with <see cref="Host.Expose"/>. Disposing it closes the object for good.
/// </summary>
/// <typeparam name="T">The type of the reading.</typeparam>
public sealed class Publication<T> : IDisposable
{
    private readonly Host _host;
    private readonly Host.Topic _topic;
    private readonly Func<T> _read;

    internal Publication(Host host, Host.Topic topic, Func<T> read)
    {
        _host = host;
        _topic = topic;
        _read = read;
    }

    /// <summary>Adds an operation that participants may ask for.</summary>
    /// <param name="action">The operation's name, once per object.</param>
    /// <param name="codec">The format of the argument. A request in another format is rejected.</param>
    /// <param name="canInvoke">
    /// Whether a participant may ask for it now. Asked again right before the operation runs, however long it waited.
    /// </param>
    /// <param name="apply">
    /// Carries the operation out, on the host only and never while another one runs. It has finished when it returns:
    /// longer work is started here and reported through readings. An exception counts as a failure part way, and so does an
    /// answer without an outcome, such as a default <see cref="Decision"/>. The reason it gives reaches only a participant
    /// who may read the object, before the operation as well as after it, and only if their connection carries it.
    /// </param>
    /// <returns>This publication, to add the next operation.</returns>
    /// <exception cref="ArgumentException">The object already has an operation of that name.</exception>
    /// <exception cref="ObjectDisposedException">The object is closed.</exception>
    public Publication<T> On<TArg>(string action, ICodec<TArg> codec, Func<string, bool> canInvoke,
        Func<Invocation, TArg, Decision> apply)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(canInvoke);
        ArgumentNullException.ThrowIfNull(apply);
        _host.Add(_topic, action, new Host.Operation(codec.Format, canInvoke, data =>
        {
            TArg argument = codec.Decode(data);
            return invocation => apply(invocation, argument);
        }));
        return this;
    }

    /// <summary>
    /// Reads the object again and sends what changed. Call it when something other than an operation changed the value or
    /// who may read it. May be called from any thread; the functions given to the host still run where it runs them.
    /// </summary>
    public void Refresh() => _host.Renew(_topic);

    /// <summary>
    /// Refreshes the object whenever Fuju state that its read function uses changes, starting now. Only what the read
    /// function itself reads is observed.
    /// </summary>
    /// <remarks>
    /// It is for a host created on Fuju's UI thread, and is called there: that thread is what notices the changes. On a
    /// server nothing does, so call <see cref="Refresh"/> after each change instead. The observation belongs to no view and
    /// goes on when the component that started it is gone.
    /// </remarks>
    /// <returns>Ends the observation, from any thread. Closing the object, or the host, ends it as well.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host was created without a UI thread, or this is not the thread it was created on.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The object is closed.</exception>
    public IDisposable Observe() => _host.Observe(_topic, () => _ = _read());

    /// <summary>
    /// Closes the object: requests that still wait for it are rejected, and participants who could read it are told that it
    /// is gone. Its name is never used again, so that a late request cannot reach another object.
    /// </summary>
    /// <remarks>
    /// When one of the object's own operations closes it, the record of that operation goes to the participants who had the
    /// object until then and whom its read permission still admits when it is asked once more. A permission that no longer
    /// admits anyone once the object is gone keeps the record from everyone.
    /// </remarks>
    public void Dispose() => _host.Close(_topic);
}
