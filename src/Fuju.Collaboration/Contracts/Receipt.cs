namespace Fuju.Collaboration;

/// <summary>The answer to one request.</summary>
public readonly struct Receipt : IEquatable<Receipt>
{
    /// <summary>Creates an answer.</summary>
    /// <param name="Number">The number of the request.</param>
    /// <param name="Outcome">What became of the operation.</param>
    /// <param name="RequiredVersion">The version of the reading that shows the result; <see langword="null"/> when there is none to wait for.</param>
    /// <param name="Reason">Why, in words the participant who asked may read; <see langword="null"/> for none.</param>
    /// <param name="Order">The operation's place in the host's order; 0 when it has none.</param>
    public Receipt(long Number, Outcome Outcome, long? RequiredVersion = null, string? Reason = null, long Order = 0)
    {
        this.Number = Number;
        this.Outcome = Outcome;
        this.RequiredVersion = RequiredVersion;
        this.Reason = Reason;
        this.Order = Order;
    }

    /// <summary>The number of the request.</summary>
    public long Number { get; init; }

    /// <summary>What became of the operation.</summary>
    public Outcome Outcome { get; init; }

    /// <summary>
    /// The version of the reading that shows the result; <see langword="null"/> when there is none to wait for. The answer
    /// and the reading arrive in either order, so a control that waits for its operation waits until the reading has this
    /// version or a later one.
    /// </summary>
    public long? RequiredVersion { get; init; }

    /// <summary>Why, in words the participant who asked may read; <see langword="null"/> for none.</summary>
    public string? Reason { get; init; }

    /// <summary>The operation's place in the host's order, as <see cref="Invocation.Order"/> gives it; 0 when it has none.</summary>
    public long Order { get; init; }

    /// <summary>The name of the object the request was for, as <see cref="Invocation.Target"/> gives it; empty when the answer does not say.</summary>
    public string Target { get => field ?? ""; init; }

    /// <summary>The name of the operation, as <see cref="Invocation.Action"/> gives it; empty when the answer does not say.</summary>
    public string Action { get => field ?? ""; init; }

    /// <inheritdoc/>
    public bool Equals(Receipt other) =>
        Number == other.Number && Outcome == other.Outcome && RequiredVersion == other.RequiredVersion && Reason == other.Reason &&
        Order == other.Order && Target == other.Target && Action == other.Action;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Receipt other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Number, (int)Outcome, RequiredVersion, Reason, Order, Target, Action);

    /// <summary>Whether two answers are equal.</summary>
    public static bool operator ==(Receipt left, Receipt right) => left.Equals(right);

    /// <summary>Whether two answers differ.</summary>
    public static bool operator !=(Receipt left, Receipt right) => !left.Equals(right);
}
