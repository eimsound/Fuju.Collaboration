using System.Diagnostics.CodeAnalysis;

namespace Fuju.Collaboration;

/// <summary>The newest value of one target that has reached this participant, from <see cref="Session.Watch{T}"/>.</summary>
/// <remarks>
/// <para>
/// A view that reads <see cref="Value"/>, <see cref="Available"/> or <see cref="Version"/>, or calls <see cref="TryRead"/>,
/// follows it, when the session was joined on the UI thread. As all state it then belongs to that thread.
/// </para>
/// <para>
/// While the session is disconnected the last value stays; <see cref="Session.IsConnected"/> tells that it may be old. When
/// the participant loses the right to read the target, or the target goes, the value goes with it. So it does when the
/// participation ends, because the host refused to continue it or the session was disposed.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the value.</typeparam>
public sealed class Reading<T> : Observable, IDisposable, Session.IView
{
    private readonly Session _session;
    private readonly string _target;
    private readonly ICodec<T> _codec;
    private readonly Lock _writing = new();

    // Replaced as a whole, so a reader never sees the value of one version with the number of another.
    private Content _content;

    internal Reading(Session session, string target, ICodec<T> codec, Session.Stored? stored)
    {
        _session = session;
        _target = target;
        _codec = codec;
        _content = stored is null ? Content.None : Read(stored);
    }

    /// <summary>Raised after the value, its version or its availability changed, on the thread the session was joined on.
    /// The readings that changed together have all changed by then.</summary>
    public event Action? Changed;

    /// <summary>The value.</summary>
    /// <exception cref="InvalidOperationException">There is none: see <see cref="Available"/>.</exception>
    /// <exception cref="ObjectDisposedException">The reading was disposed.</exception>
    public T Value
    {
        get
        {
            Content content = Current;
            if (content.Version == 0)
                Throw(content);
            return content.Value;
        }
    }

    /// <summary>Whether there is a value. There is none while the target does not exist or the participant may not read it, nor
    /// while its value is longer than the connection carries or cannot be read with the codec. In a session that reads on
    /// demand there is none either until the first has arrived.</summary>
    public bool Available => Current.Version != 0;

    /// <summary>The version of the value, or zero when there is none. A <see cref="Receipt.RequiredVersion"/> is reached once
    /// this is as high.</summary>
    public long Version => Current.Version;

    /// <summary>Takes the value and its version at one moment, if there is a value.</summary>
    /// <remarks>In a session joined without a UI thread the reading can change between two looks at it: a value that was
    /// <see cref="Available"/> may be gone, and <see cref="Value"/> and <see cref="Version"/> may be of different
    /// versions.</remarks>
    /// <param name="value">The value, or the default when there is none.</param>
    /// <param name="version">The version of the value, or zero when there is none.</param>
    /// <returns>Whether there is a value: see <see cref="Available"/>.</returns>
    public bool TryRead([MaybeNullWhen(false)] out T value, out long version)
    {
        Content content = Current;
        value = content.Value;
        version = content.Version;
        return version != 0;
    }

    /// <summary>How much of what arrived in the session it has seen; see <see cref="Session.Stored.Stamp"/>.</summary>
    internal long Stamp { get; set; }

    string Session.IView.Target => _target;

    private Content Current => _session.IsTracked ? Get(ref _content) : Volatile.Read(ref _content);

    /// <summary>Stops following the target and lets go of the value.</summary>
    public void Dispose()
    {
        _session.Unwatch(this);
        Replace(Content.Disposed);
    }

    bool Session.IView.Show(Session.Stored stored)
    {
        // Not newer: the reading was created after this arrived.
        if (stored.Stamp <= Stamp)
            return false;
        Stamp = stored.Stamp;
        return Replace(Read(stored));
    }

    void Session.IView.Raise()
    {
        if (!ReferenceEquals(_content, Content.Disposed))
            _session.Raise(Changed);
    }

    // Once disposed it stays so, whatever another thread was about to show.
    private bool Replace(Content content)
    {
        lock (_writing)
        {
            if (ReferenceEquals(_content, content) || ReferenceEquals(_content, Content.Disposed))
                return false;
            if (_session.IsTracked)
                Set(ref _content, content);
            else
                Volatile.Write(ref _content, content);
            return true;
        }
    }

    // A value that cannot be read is no reason to end the session, but the application has to hear of it: without a value the
    // reading looks like one of a target the participant may not see.
    private Content Read(Session.Stored stored)
    {
        if (stored.Data is not { } data)
            return Content.None;
        InvalidOperationException problem;
        try
        {
            if (stored.Format == _codec.Format)
                return new Content(_codec.Decode(data), stored.Version);
            problem = new InvalidOperationException(Session.Mismatch(_target, stored.Format, _codec.Format));
        }
        catch (Exception exception)
        {
            problem = new InvalidOperationException($"The value of '{_target}' could not be read as '{_codec.Format}'.", exception);
        }

        _session.Report(problem);
        return new Content(problem);
    }

    private void Throw(Content content)
    {
        ObjectDisposedException.ThrowIf(ReferenceEquals(content, Content.Disposed), this);
        throw content.Problem is { } problem
            ? new InvalidOperationException(problem.Message, problem.InnerException)
            : new InvalidOperationException($"'{_target}' is not available to this participant.");
    }

    private sealed class Content
    {
        public static readonly Content None = new(null);
        public static readonly Content Disposed = new(null);

        public readonly T Value;
        public readonly long Version;
        public readonly Exception? Problem;

        public Content(T value, long version)
        {
            Value = value;
            Version = version;
        }

        public Content(Exception? problem)
        {
            Value = default!;
            Problem = problem;
        }
    }
}
