using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Fuju.Collaboration.Generators;

/// <summary>Why a declaration cannot be generated, and the symbol to say it at.</summary>
internal sealed class Problem(DiagnosticDescriptor descriptor, ISymbol symbol, params object[] arguments)
{
    public DiagnosticDescriptor Descriptor { get; } = descriptor;

    public ISymbol Symbol { get; } = symbol;

    public object[] Arguments { get; } = arguments;
}

/// <summary>A property that participants read.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Type">Its type, as written in generated code.</param>
/// <param name="Codec">The member of <c>Codecs</c> that carries it.</param>
/// <param name="Documentation">Its documentation id, from which the generated property inherits.</param>
internal sealed record SharedReading(string Name, string Type, string Codec, string Documentation);

/// <summary>A method that participants ask the host to run.</summary>
/// <param name="Name">Its name, which is also the name of the action.</param>
/// <param name="Interface">The interface that declares it; empty for a model's method.</param>
/// <param name="Parameter">The name of its parameter; empty if it takes none.</param>
/// <param name="Type">The type of its parameter, as written in generated code.</param>
/// <param name="Codec">The member of <c>Codecs</c> that carries its argument.</param>
/// <param name="Documentation">Its documentation id, from which the generated method inherits.</param>
internal sealed record SharedOperation(string Name, string Interface, string Parameter, string Type, string Codec, string Documentation);

/// <summary>
/// What is generated for one shared type. It holds only names, so that an edit which leaves the declaration as it is
/// generates nothing again.
/// </summary>
internal sealed partial record SharedContract(
    string Namespace,
    string Accessibility,
    string Name,
    string Type,
    bool IsInterface,
    string Documentation,
    EquatableArray<SharedReading> Readings,
    EquatableArray<SharedOperation> Operations)
{
    private const string Shared = "Fuju.Collaboration.SharedAttribute";
    private const string Operation = "Fuju.Collaboration.OperationAttribute";

    // Names the generated proxy has for itself or from object.
    private static readonly string[] Reserved =
        ["Dispose", "Reading", "Equals", "Finalize", "GetHashCode", "GetType", "MemberwiseClone", "ReferenceEquals", "ToString"];

    /// <summary>The metadata name of the attribute that marks an interface or a reading.</summary>
    public const string SharedAttribute = Shared;

    /// <summary>The metadata name of the attribute that marks an operation.</summary>
    public const string OperationAttribute = Operation;

    /// <summary>The first member that a class itself marks: the one its contract is generated for.</summary>
    public static ISymbol? FirstMarked(INamedTypeSymbol type) => type.GetMembers().FirstOrDefault(IsMarked);

    /// <summary>
    /// Reads the contract a type declares. Returns <see langword="null"/> when the type shares nothing, and when it
    /// declares something that cannot be generated: <paramref name="problems"/> then says what.
    /// </summary>
    public static SharedContract? Read(INamedTypeSymbol type, List<Problem> problems)
    {
        bool isInterface = type.TypeKind == TypeKind.Interface;
        if (!DeclaresContract(type))
            return null;

        if (TypeProblem(type) is { } typeProblem)
        {
            problems.Add(new Problem(Descriptors.Type, type, type.Name, typeProblem));
            return null;
        }

        string name = NameOf(type);
        var readings = new List<SharedReading>();
        var operations = new List<SharedOperation>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (ISymbol member in MembersOf(type))
        {
            bool reserved = Reserved.Contains(member.Name) || member.Name == name + "Proxy" || (member is IPropertySymbol && member.Name == "Snapshot");
            string? problem = reserved ? "has a name that the generated code needs for itself"
                : !names.Add(member.Name) ? "has the same name as another shared member"
                : null;
            if (member is IMethodSymbol method)
            {
                problem ??= OperationProblem(method, isInterface);
                if (problem is null)
                    operations.Add(OperationOf(method, isInterface));
            }
            else if (member is IPropertySymbol property)
            {
                problem ??= ReadingProblem(property, isInterface);
                if (problem is null)
                    readings.Add(new SharedReading(Escape(property.Name), Display(property.Type), CodecOf(property.Type)!, DocumentationOf(property)));
            }
            else
            {
                problem = "is an event, and events are not carried: a reading reports its own changes";
            }

            if (problem is not null)
                problems.Add(new Problem(member is IMethodSymbol ? Descriptors.Operation : Descriptors.Reading, member, member.Name, problem));
        }

        if (problems.Count == 0 && readings.Count == 0)
            problems.Add(new Problem(Descriptors.NoReading, type, type.Name));
        if (NameProblem(type, name) is { } nameProblem)
            problems.Add(nameProblem);

        if (problems.Count > 0)
            return null;

        // By name, so that moving a declaration changes nothing that the two ends must agree on.
        readings.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return new SharedContract(
            type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            type.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public ? "public" : "internal",
            name,
            Display(type),
            isInterface,
            DocumentationOf(type),
            new EquatableArray<SharedReading>(readings),
            new EquatableArray<SharedOperation>(operations));
    }

    private static bool DeclaresContract(INamedTypeSymbol type) =>
        (type.TypeKind == TypeKind.Interface && Has(type, Shared)) || FirstMarked(type) is not null;

    private static bool IsMarked(ISymbol member) => member switch
    {
        IPropertySymbol => Has(member, Shared),
        IMethodSymbol => Has(member, Operation),
        _ => false,
    };

    private static bool Has(ISymbol symbol, string attribute)
    {
        foreach (AttributeData data in symbol.GetAttributes())
        {
            if (data.AttributeClass is { } type && type.ToDisplayString() == attribute)
                return true;
        }

        return false;
    }

    private static string? TypeProblem(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface && !Has(type, Shared))
            return "is an interface that marks its members; mark the interface itself [Shared]";
        if (type.TypeKind is not (TypeKind.Interface or TypeKind.Class))
            return "is not a class, so the host would change a copy of it";
        if (type.IsStatic)
            return "is static, so there is no object to share";
        if (type.IsGenericType)
            return "is generic";
        if (type.ContainingType is { } outer)
            return "is nested in '" + outer.Name + "'";
        return type.IsFileLocal ? "is local to its file" : null;
    }

    /// <summary>
    /// The members a type shares, its own and those it inherits: every instance member of an interface, and the marked
    /// members of a class.
    /// </summary>
    private static List<ISymbol> MembersOf(INamedTypeSymbol type)
    {
        var members = new List<ISymbol>();
        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (INamedTypeSymbol declaring in new[] { type }.Concat(type.AllInterfaces))
            {
                foreach (ISymbol member in declaring.GetMembers())
                {
                    if ((!member.IsStatic || member.IsAbstract)
                        && member is IPropertySymbol or IEventSymbol
                            or IMethodSymbol { MethodKind: not (MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove) })
                    {
                        members.Add(member);
                    }
                }
            }

            return members;
        }

        for (INamedTypeSymbol? declaring = type; declaring is not null; declaring = declaring.BaseType)
        {
            foreach (ISymbol member in declaring.GetMembers())
            {
                if (IsMarked(member) && !members.Any(known => Overrides(known, member)))
                    members.Add(member);
            }
        }

        return members;
    }

    private static bool Overrides(ISymbol member, ISymbol other)
    {
        for (ISymbol? m = member; m is not null; m = m is IMethodSymbol method ? method.OverriddenMethod : ((IPropertySymbol)m).OverriddenProperty)
        {
            if (SymbolEqualityComparer.Default.Equals(m, other))
                return true;
        }

        return false;
    }

    private static string? ReadingProblem(IPropertySymbol property, bool isInterface)
    {
        if (property.IsStatic)
            return "is static";
        if (property.IsIndexer)
            return "is an indexer";
        if (property.RefKind != RefKind.None)
            return "returns by reference";
        if (property.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
            return "is not public";
        if (property.GetMethod is not { DeclaredAccessibility: Microsoft.CodeAnalysis.Accessibility.Public })
            return "has no public getter";
        if (isInterface && property.SetMethod is not null)
            return "has a setter, which a participant cannot run; declare an operation that says what is meant";
        if (isInterface && !property.IsAbstract)
            return "has a body, which would run on the participant's side";
        return CodecOf(property.Type) is null ? "has the type '" + property.Type.ToDisplayString() + "'" : null;
    }

    private static string? OperationProblem(IMethodSymbol method, bool isInterface)
    {
        if (method.IsStatic)
            return "is static";
        if (method.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public)
            return "is not public";
        if (method.IsGenericMethod)
            return "is generic";
        if (isInterface && !method.IsAbstract)
            return "has a body, which would run on the participant's side";
        if (!method.ReturnsVoid)
            return "returns '" + method.ReturnType.ToDisplayString() + "'";
        if (method.IsAsync)
            return "is async void, so the host would answer before it has finished";
        if (method.Parameters.Length == 0)
            return null;
        if (method.Parameters.Length > 1)
            return "takes " + method.Parameters.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " arguments";
        if (method.Parameters[0].RefKind != RefKind.None)
            return "takes its argument by reference";
        return CodecOf(method.Parameters[0].Type) is null ? "takes a '" + method.Parameters[0].Type.ToDisplayString() + "'" : null;
    }

    private static SharedOperation OperationOf(IMethodSymbol method, bool isInterface)
    {
        IParameterSymbol? parameter = method.Parameters.FirstOrDefault();
        return new SharedOperation(
            Escape(method.Name),
            isInterface ? Display(method.ContainingType) : "",
            parameter is null ? "" : Escape(parameter.Name),
            parameter is null ? "" : Display(parameter.Type),
            parameter is null ? "Int32" : CodecOf(parameter.Type)!,
            DocumentationOf(method));
    }

    /// <summary>The member of <c>Codecs</c> for a type, or <see langword="null"/> when a value of it cannot be shared.</summary>
    private static string? CodecOf(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Int32 => "Int32",
        SpecialType.System_Int64 => "Int64",
        SpecialType.System_Double => "Double",
        SpecialType.System_Boolean => "Boolean",
        SpecialType.System_String when type.NullableAnnotation != NullableAnnotation.Annotated => "String",
        _ => null,
    };

    /// <summary>The name that generated names are made of: the type's own, without the <c>I</c> of an interface.</summary>
    private static string NameOf(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Interface && type.Name.Length > 1 && type.Name[0] == 'I' && char.IsUpper(type.Name[1])
            ? type.Name.Substring(1)
            : type.Name;

    /// <summary>A generated name that is not free, or <see langword="null"/>.</summary>
    private static Problem? NameProblem(INamedTypeSymbol type, string name)
    {
        INamespaceSymbol space = type.ContainingNamespace;
        foreach (string generated in new[] { name + "Sharing", name + "Proxy" })
        {
            foreach (INamedTypeSymbol other in space.GetTypeMembers(generated, 0))
            {
                if (!other.DeclaringSyntaxReferences.All(static r => SharedGenerator.IsGenerated(r.SyntaxTree.FilePath)))
                    return new Problem(Descriptors.NameTaken, type, type.Name, generated, "is already declared");
            }
        }

        foreach (INamedTypeSymbol other in space.GetTypeMembers(name, 0).Concat(space.GetTypeMembers("I" + name, 0)))
        {
            if (!SymbolEqualityComparer.Default.Equals(other, type) && NameOf(other) == name && DeclaresContract(other))
                return new Problem(Descriptors.NameTaken, type, type.Name, name + "Proxy", "sharing '" + other.Name + "' generates too");
        }

        return null;
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static string DocumentationOf(ISymbol symbol) => symbol.GetDocumentationCommentId() ?? "";

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
