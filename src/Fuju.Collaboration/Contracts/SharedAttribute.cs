namespace Fuju.Collaboration;

/// <summary>
/// Declares what a host can share: on an interface, its properties as readings and its methods as operations; on
/// a model's property, that property as a reading.
/// </summary>
/// <remarks>
/// <para>
/// The declaration by itself gives nobody access. The host exposes an object, and says there who may read it and who may
/// run each operation. A setter is never an operation, not even a public one.
/// </para>
/// <code>
/// [Shared]
/// public interface ICounter
/// {
///     int Value { get; }
///     void Add(int amount);
/// }
/// </code>
/// <para>Nothing reads the attribute at run time.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class SharedAttribute : Attribute
{
}
