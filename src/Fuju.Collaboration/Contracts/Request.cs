namespace Fuju.Collaboration;

/// <summary>An operation a session has asked for, handed back at once: its number, and the answer to come.</summary>
public readonly struct Request : IEquatable<Request>
{
    /// <summary>Creates a request.</summary>
    /// <param name="Number">The number of the request, which its answer repeats.</param>
    /// <param name="Completion">The answer, when it comes.</param>
    public Request(long Number, Task<Receipt> Completion)
    {
        this.Number = Number;
        this.Completion = Completion;
    }

    /// <summary>The number of the request, which <see cref="Receipt.Number"/> repeats.</summary>
    public long Number { get; init; }

    /// <summary>
    /// The answer, when it comes: <see cref="Outcome.Unknown"/> once it can no longer be learned whether the operation ran.
    /// A control that lets the user press again without waiting need not await it.
    /// </summary>
    public Task<Receipt> Completion { get; init; }

    /// <inheritdoc/>
    public bool Equals(Request other) => Number == other.Number && Completion == other.Completion;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Request other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Number, Completion);

    /// <summary>Whether two values are the same request.</summary>
    public static bool operator ==(Request left, Request right) => left.Equals(right);

    /// <summary>Whether two values are different requests.</summary>
    public static bool operator !=(Request left, Request right) => !left.Equals(right);
}
