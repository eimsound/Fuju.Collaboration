using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Fuju.Collaboration.Generators;

/// <summary>Says why a <c>[Shared]</c> or <c>[Operation]</c> declaration cannot be generated (FUJUC0001 to FUJUC0005).</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SharedAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Descriptors.Type, Descriptors.Reading, Descriptors.Operation, Descriptors.NoReading, Descriptors.NameTaken];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName(SharedContract.SharedAttribute) is not null)
                start.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var problems = new List<Problem>();
        SharedContract.Read(type, problems);
        foreach (Problem problem in problems)
        {
            // An inherited member may be declared in another assembly: the type that inherits it is then the place to say so.
            Location location = problem.Symbol.Locations.FirstOrDefault(l => l.SourceTree is { } tree && context.Compilation.ContainsSyntaxTree(tree))
                ?? type.Locations[0];
            context.ReportDiagnostic(Diagnostic.Create(problem.Descriptor, location, problem.Arguments));
        }
    }
}
