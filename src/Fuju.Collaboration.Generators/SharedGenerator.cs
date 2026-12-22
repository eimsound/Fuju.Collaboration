using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Fuju.Collaboration.Generators;

/// <summary>
/// For each interface marked <c>[Shared]</c>, and each class with members marked <c>[Shared]</c> and
/// <c>[Operation]</c>, generates how a host exposes such an object and how a participant opens it:
/// <c>host.ExposeCounter(target, model, canRead, canInvoke)</c> and <c>session.OpenCounter(target)</c> for an
/// <c>ICounter</c> or a <c>Counter</c>. The code calls the same public members that an application calls by hand.
/// </summary>
/// <remarks>
/// The generator reads declarations only. The body of a <c>[State]</c> property is written by Fuju's own generator, which
/// this one cannot see and does not need. A declaration that cannot be generated produces nothing;
/// <see cref="SharedAnalyzer"/> says why.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class SharedGenerator : IIncrementalGenerator
{
    private const string Suffix = ".Shared.g.cs";

    /// <summary>Whether a source file is one that this generator wrote.</summary>
    internal static bool IsGenerated(string path) =>
        path.EndsWith(Suffix, StringComparison.Ordinal) && path.IndexOf(nameof(SharedGenerator), StringComparison.Ordinal) >= 0;

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        Register(context, SharedContract.SharedAttribute);
        Register(context, SharedContract.OperationAttribute);
    }

    private static void Register(IncrementalGeneratorInitializationContext context, string attribute)
    {
        IncrementalValuesProvider<SharedContract> contracts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                attribute,
                static (node, _) => node is InterfaceDeclarationSyntax or PropertyDeclarationSyntax or MethodDeclarationSyntax,
                static (match, _) => Read(match.TargetSymbol))
            .Where(static contract => contract is not null)
            .Select(static (contract, _) => contract!);

        context.RegisterSourceOutput(contracts, static (output, contract) =>
            output.AddSource((contract.Namespace.Length > 0 ? contract.Namespace.Replace("@", "") + "." : "") + contract.Name + Suffix, contract.Render()));
    }

    private static SharedContract? Read(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type)
            return SharedContract.Read(type, []);

        // A class is generated once, for the first member it marks. An interface is generated for its own mark. The mark of
        // a partial member may be on either part; the type lists the defining one.
        symbol = (symbol as IPropertySymbol)?.PartialDefinitionPart ?? (symbol as IMethodSymbol)?.PartialDefinitionPart ?? symbol;
        type = symbol.ContainingType;
        return type.TypeKind != TypeKind.Interface && SymbolEqualityComparer.Default.Equals(SharedContract.FirstMarked(type), symbol)
            ? SharedContract.Read(type, [])
            : null;
    }
}
