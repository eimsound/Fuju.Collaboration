namespace Fuju.Collaboration;

/// <summary>What the application answers when the host has it run an operation.</summary>
public readonly struct Decision : IEquatable<Decision>
{
    /// <summary>Creates an answer.</summary>
    /// <param name="Outcome">What became of the operation.</param>
    /// <param name="Reason">Why, in words the participant who asked may read; <see langword="null"/> for none.</param>
    public Decision(Outcome Outcome, string? Reason = null)
    {
        this.Outcome = Outcome;
        this.Reason = Reason;
    }

    /// <summary>The application did what was asked.</summary>
    public static Decision Done => new(Outcome.Applied);

    /// <summary>What became of the operation.</summary>
    public Outcome Outcome { get; init; }

    /// <summary>Why, in words the participant who asked may read; <see langword="null"/> for none.</summary>
    public string? Reason { get; init; }

    /// <summary>The application refused, having changed nothing.</summary>
    /// <param name="reason">Why, in words the participant who asked may read; <see langword="null"/> for none.</param>
    public static Decision Reject(string? reason = null) => new(Outcome.Rejected, reason);

    /// <summary>The operation went wrong. Part of it may have taken effect.</summary>
    /// <param name="reason">Why, in words the participant who asked may read; <see langword="null"/> for none.</param>
    public static Decision Fail(string? reason = null) => new(Outcome.Failed, reason);

    /// <inheritdoc/>
    public bool Equals(Decision other) => Outcome == other.Outcome && Reason == other.Reason;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Decision other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine((int)Outcome, Reason);

    /// <summary>Whether two answers are equal.</summary>
    public static bool operator ==(Decision left, Decision right) => left.Equals(right);

    /// <summary>Whether two answers differ.</summary>
    public static bool operator !=(Decision left, Decision right) => !left.Equals(right);
}
