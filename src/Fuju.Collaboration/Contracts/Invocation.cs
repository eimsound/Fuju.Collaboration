namespace Fuju.Collaboration;

/// <summary>An operation as the host runs it: who asked, for what, and when it had its turn.</summary>
public readonly struct Invocation : IEquatable<Invocation>
{
    /// <summary>Creates an invocation.</summary>
    /// <param name="Actor">The participant who asked, as the host knows them.</param>
    /// <param name="Number">The number of the request, counted by the participant's session.</param>
    /// <param name="Order">The operation's place in the order in which the host runs operations, whoever asked.</param>
    /// <param name="Target">The name the object is exposed under.</param>
    /// <param name="Action">The name of the operation.</param>
    /// <param name="Version">The version of the object's reading when the operation had its turn; 0 when it is not known.</param>
    public Invocation(string Actor, long Number, long Order, string Target, string Action, long Version = 0)
    {
        this.Actor = Actor;
        this.Number = Number;
        this.Order = Order;
        this.Target = Target;
        this.Action = Action;
        this.Version = Version;
    }

    /// <summary>The participant who asked, as the host knows them.</summary>
    public string Actor { get; init; }

    /// <summary>
    /// The number of the request, counted by the participant's session. With <see cref="Actor"/> it tells the request from
    /// every other: pressing a button twice makes two numbers.
    /// </summary>
    public long Number { get; init; }

    /// <summary>The operation's place in the order in which the host runs operations, whoever asked.</summary>
    public long Order { get; init; }

    /// <summary>The name the object is exposed under.</summary>
    public string Target { get; init; }

    /// <summary>The name of the operation.</summary>
    public string Action { get; init; }

    /// <summary>
    /// The version of the object's reading when the operation had its turn, before it changed anything; 0 when it is not
    /// known, because the value could not be read or the object has closed.
    /// </summary>
    /// <remarks>
    /// An argument can name the version it was made from, as a <see cref="TextDraft"/> does. The object is unchanged since
    /// then if that is this version and not 0. A 0 never means unchanged, also when the participant names one. Only the
    /// host is given the version: in an <see cref="OperationRecord"/> it is 0.
    /// </remarks>
    public long Version { get; init; }

    /// <inheritdoc/>
    public bool Equals(Invocation other) =>
        Actor == other.Actor && Number == other.Number && Order == other.Order && Target == other.Target && Action == other.Action &&
        Version == other.Version;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Invocation other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Actor, Number, Order, Target, Action, Version);

    /// <summary>Whether two invocations are equal.</summary>
    public static bool operator ==(Invocation left, Invocation right) => left.Equals(right);

    /// <summary>Whether two invocations differ.</summary>
    public static bool operator !=(Invocation left, Invocation right) => !left.Equals(right);
}
