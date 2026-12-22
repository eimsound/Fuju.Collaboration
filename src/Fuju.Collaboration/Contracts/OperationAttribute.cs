namespace Fuju.Collaboration;

/// <summary>Declares a model's method as an operation, which participants can ask the host to run.</summary>
/// <remarks>
/// <para>
/// The declaration by itself gives nobody access: the host says who may run it when it exposes the object. An operation
/// says what is meant, so that two participants who each add 1 to the same number add 2.
/// </para>
/// <code>
/// public sealed partial class Counter : Observable
/// {
///     [State, Shared] public partial int Value { get; private set; }
///
///     [Operation] public void Add(int amount) =&gt; Value += amount;
/// }
/// </code>
/// <para>
/// The methods of an interface marked <see cref="SharedAttribute"/> are operations without it. Nothing reads the
/// attribute at run time.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class OperationAttribute : Attribute
{
}
