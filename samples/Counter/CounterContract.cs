namespace CounterSample;

/// <summary>What the host's application and a guest's agree on: the names of the number and of what can be asked for.</summary>
public static class CounterContract
{
    /// <summary>The contract both sides state when a person joins.</summary>
    public const string Name = "counter/1";

    /// <summary>The number everyone sees, an integer.</summary>
    public const string Count = "count";

    /// <summary>Asks the host to add an integer to the number.</summary>
    public const string Add = "add";
}
