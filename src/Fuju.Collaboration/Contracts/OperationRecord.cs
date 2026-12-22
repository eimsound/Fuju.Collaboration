namespace Fuju.Collaboration;

/// <summary>An operation and what became of it, as the host tells the participants who may know.</summary>
public readonly struct OperationRecord : IEquatable<OperationRecord>
{
    /// <summary>Creates a record.</summary>
    /// <param name="Invocation">Who asked for what, and its place in the host's order.</param>
    /// <param name="Outcome">What became of it.</param>
    public OperationRecord(Invocation Invocation, Outcome Outcome)
    {
        this.Invocation = Invocation;
        this.Outcome = Outcome;
    }

    /// <summary>Who asked for what, and its place in the host's order.</summary>
    public Invocation Invocation { get; init; }

    /// <summary>What became of it.</summary>
    public Outcome Outcome { get; init; }

    /// <inheritdoc/>
    public bool Equals(OperationRecord other) => Invocation == other.Invocation && Outcome == other.Outcome;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is OperationRecord other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Invocation, (int)Outcome);

    /// <summary>Whether two records are equal.</summary>
    public static bool operator ==(OperationRecord left, OperationRecord right) => left.Equals(right);

    /// <summary>Whether two records differ.</summary>
    public static bool operator !=(OperationRecord left, OperationRecord right) => !left.Equals(right);
}
