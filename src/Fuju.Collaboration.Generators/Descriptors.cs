using Microsoft.CodeAnalysis;

namespace Fuju.Collaboration.Generators;

/// <summary>Every diagnostic of the <c>[Shared]</c> and <c>[Operation]</c> declarations. The ids are stable.</summary>
internal static class Descriptors
{
    private const string Values = "an int, a long, a double, a bool or a string that is never null";

    public static readonly DiagnosticDescriptor Type = Error(
        "FUJUC0001",
        "Type cannot be shared",
        "'{0}' {1}; a shared type is an interface marked [Shared], or a class whose members are marked, that is neither generic nor nested");

    public static readonly DiagnosticDescriptor Reading = Error(
        "FUJUC0002",
        "Reading cannot be shared",
        "'{0}' {1}; a shared reading is a public property of the object that is read only, " + Values);

    public static readonly DiagnosticDescriptor Operation = Error(
        "FUJUC0003",
        "Operation cannot be shared",
        "'{0}' {1}; an operation is a public method of the object that returns void and takes nothing, or one value: " + Values);

    public static readonly DiagnosticDescriptor NoReading = Error(
        "FUJUC0004",
        "Shared type has no reading",
        "'{0}' has no shared reading, so nothing is generated for it; declare at least one property that participants read");

    public static readonly DiagnosticDescriptor NameTaken = Error(
        "FUJUC0005",
        "Generated name is taken",
        "Sharing '{0}' generates '{1}', which {2}; rename one of them or move it to another namespace");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "Fuju.Collaboration", DiagnosticSeverity.Error, isEnabledByDefault: true);
}
