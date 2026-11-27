using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Boxes.Analyzer;

/// <summary>
/// Data-driven static Roslyn DiagnosticAnalyzer configured via MSBuild &lt;AdditionalFiles Include="architecture.rules.json" /&gt;.
/// Enforces C4ARCH001 (illegal edge), C4ARCH002 (illegal symbol kind), C4ARCH003 (unmapped symbol),
/// and C4ARCH004 (forbidden infrastructure / stereotype violation).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class C4ArchitectureAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(
            DiagnosticDescriptors.IllegalCrossComponentDependency,
            DiagnosticDescriptors.IllegalSymbolKindAcrossEdge,
            DiagnosticDescriptors.UnmappedArchitecturalSymbol,
            DiagnosticDescriptors.ForbiddenInfrastructureDependency);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationStart =>
        {
            var rulesFile = compilationStart.Options.AdditionalFiles
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f.Path), "architecture.rules.json", StringComparison.OrdinalIgnoreCase));

            if (rulesFile == null)
            {
                return;
            }

            var sourceText = rulesFile.GetText(compilationStart.CancellationToken);
            if (sourceText == null)
            {
                return;
            }

            var index = RulesetLoader.TryLoad(sourceText.ToString());
            if (index == null)
            {
                return;
            }

            compilationStart.RegisterSymbolAction(
                symbolCtx => AnalyzeNamedType(symbolCtx, index),
                SymbolKind.NamedType);

            compilationStart.RegisterOperationAction(
                opCtx => AnalyzeOperation(opCtx, index),
                OperationKind.Invocation,
                OperationKind.ObjectCreation,
                OperationKind.FieldReference,
                OperationKind.PropertyReference);
        });
    }

    private static void AnalyzeNamedType(SymbolAnalysisContext context, CompiledRulesetIndex index)
    {
        if (context.Symbol is not INamedTypeSymbol namedType || namedType.IsImplicitlyDeclared)
        {
            return;
        }

        var location = namedType.Locations.FirstOrDefault(l => l.IsInSource);
        if (location == null)
        {
            return;
        }

        var assemblyName = namedType.ContainingAssembly?.Name ?? string.Empty;
        var ns = namedType.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (ns == "<global namespace>")
        {
            ns = string.Empty;
        }

        var marker = ExtractComponentMarker(namedType);
        var sourceComp = index.Resolve(assemblyName, ns, marker);

        if (sourceComp == null)
        {
            if (index.IsArchitecturalAssembly(assemblyName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.UnmappedArchitecturalSymbol,
                    location,
                    namedType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    assemblyName,
                    ns));
            }

            return;
        }

        // Base type
        if (namedType.BaseType != null && namedType.BaseType.SpecialType == SpecialType.None)
        {
            CheckTypeReference(context.ReportDiagnostic, index, sourceComp, namedType.BaseType, location);
        }

        // Interfaces
        foreach (var iface in namedType.Interfaces)
        {
            CheckTypeReference(context.ReportDiagnostic, index, sourceComp, iface, location);
        }

        // Fields, properties, method signatures
        foreach (var member in namedType.GetMembers())
        {
            if (member.IsImplicitlyDeclared)
            {
                continue;
            }

            var memberLoc = member.Locations.FirstOrDefault(l => l.IsInSource) ?? location;
            switch (member)
            {
                case IFieldSymbol field:
                    CheckTypeReference(context.ReportDiagnostic, index, sourceComp, field.Type, memberLoc);
                    break;
                case IPropertySymbol prop:
                    CheckTypeReference(context.ReportDiagnostic, index, sourceComp, prop.Type, memberLoc);
                    break;
                case IMethodSymbol method when method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor:
                    CheckTypeReference(context.ReportDiagnostic, index, sourceComp, method.ReturnType, memberLoc);
                    foreach (var p in method.Parameters)
                    {
                        CheckTypeReference(context.ReportDiagnostic, index, sourceComp, p.Type, memberLoc);
                    }

                    break;
            }
        }
    }

    private static void AnalyzeOperation(OperationAnalysisContext context, CompiledRulesetIndex index)
    {
        var containingSymbol = context.ContainingSymbol;
        var containingType = containingSymbol as INamedTypeSymbol ?? containingSymbol?.ContainingType;
        if (containingType == null)
        {
            return;
        }

        var assemblyName = containingType.ContainingAssembly?.Name ?? string.Empty;
        var ns = containingType.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (ns == "<global namespace>")
        {
            ns = string.Empty;
        }

        var sourceComp = index.Resolve(assemblyName, ns, ExtractComponentMarker(containingType));
        if (sourceComp == null)
        {
            return;
        }

        var location = context.Operation.Syntax.GetLocation();
        INamedTypeSymbol? targetType = context.Operation switch
        {
            IInvocationOperation inv => inv.TargetMethod.ContainingType,
            IObjectCreationOperation creation => creation.Type as INamedTypeSymbol,
            IFieldReferenceOperation fieldRef => fieldRef.Field.ContainingType,
            IPropertyReferenceOperation propRef => propRef.Property.ContainingType,
            _ => null
        };

        if (targetType != null)
        {
            CheckTypeReference(context.ReportDiagnostic, index, sourceComp, targetType, location);
        }

        if (context.Operation is IInvocationOperation invocation)
        {
            foreach (var typeArg in invocation.TargetMethod.TypeArguments)
            {
                CheckTypeReference(context.ReportDiagnostic, index, sourceComp, typeArg, location);
            }
        }
    }

    private static void CheckTypeReference(
        Action<Diagnostic> report,
        CompiledRulesetIndex index,
        AnalyzerComponentRule sourceComp,
        ITypeSymbol rawType,
        Location location)
    {
        if (rawType is IArrayTypeSymbol arrayType)
        {
            CheckTypeReference(report, index, sourceComp, arrayType.ElementType, location);
            return;
        }

        if (rawType is not INamedTypeSymbol targetType || targetType.SpecialType != SpecialType.None)
        {
            return;
        }

        foreach (var typeArg in targetType.TypeArguments)
        {
            CheckTypeReference(report, index, sourceComp, typeArg, location);
        }

        var targetAssembly = targetType.ContainingAssembly?.Name ?? string.Empty;
        var targetNs = targetType.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (targetNs == "<global namespace>")
        {
            targetNs = string.Empty;
        }

        var displayName = targetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        // C4ARCH004: Forbidden external infrastructure namespace.
        if (!sourceComp.AllowExternalInfra && index.IsForbiddenInfraNamespace(targetNs))
        {
            report(Diagnostic.Create(
                DiagnosticDescriptors.ForbiddenInfrastructureDependency,
                location,
                sourceComp.ComponentId,
                displayName,
                targetNs));
            return;
        }

        var targetComp = index.Resolve(targetAssembly, targetNs, ExtractComponentMarker(targetType));
        if (targetComp == null)
        {
            return;
        }

        if (string.Equals(sourceComp.ComponentId, targetComp.ComponentId, StringComparison.Ordinal))
        {
            return;
        }

        // C4ARCH001: Undeclared cross-component edge.
        if (!index.TryGetAllowedEdge(sourceComp.ComponentId, targetComp.ComponentId, out var edge) || edge == null)
        {
            report(Diagnostic.Create(
                DiagnosticDescriptors.IllegalCrossComponentDependency,
                location,
                sourceComp.ComponentId,
                displayName,
                targetComp.ComponentId));
            return;
        }

        // C4ARCH004: Target stereotype restriction.
        if (sourceComp.AllowedStereotypeTargets.Count > 0
            && !sourceComp.AllowedStereotypeTargets.Contains(targetComp.Stereotype))
        {
            report(Diagnostic.Create(
                DiagnosticDescriptors.ForbiddenInfrastructureDependency,
                location,
                sourceComp.ComponentId,
                displayName,
                "stereotype=" + targetComp.Stereotype));
            return;
        }

        // C4ARCH002: Allowed symbol kind restriction across valid edge.
        var symbolKindName = ClassifySymbolKind(targetType);
        if (edge.AllowedSymbolKinds.Count > 0 && !edge.AllowedSymbolKinds.Contains(symbolKindName))
        {
            report(Diagnostic.Create(
                DiagnosticDescriptors.IllegalSymbolKindAcrossEdge,
                location,
                sourceComp.ComponentId,
                displayName,
                symbolKindName,
                targetComp.ComponentId,
                string.Join(", ", edge.AllowedSymbolKinds.OrderBy(k => k, StringComparer.Ordinal))));
        }
    }

    private static string ClassifySymbolKind(INamedTypeSymbol symbol)
    {
        if (symbol.TypeKind == TypeKind.Interface)
        {
            return "Interface";
        }

        if (symbol.TypeKind == TypeKind.Enum)
        {
            return "Enum";
        }

        if (symbol.TypeKind == TypeKind.Delegate)
        {
            return "Delegate";
        }

        if (symbol.IsRecord)
        {
            return "Record";
        }

        if (symbol.TypeKind == TypeKind.Struct)
        {
            return "Struct";
        }

        return "Class";
    }

    private static string? ExtractComponentMarker(INamedTypeSymbol symbol)
    {
        var typeMarker = FindComponentAttributeValue(symbol.GetAttributes());
        if (!string.IsNullOrWhiteSpace(typeMarker))
        {
            return typeMarker;
        }

        if (symbol.ContainingAssembly != null)
        {
            return FindComponentAttributeValue(symbol.ContainingAssembly.GetAttributes());
        }

        return null;
    }

    private static string? FindComponentAttributeValue(ImmutableArray<AttributeData> attributes)
    {
        foreach (var attr in attributes)
        {
            var name = attr.AttributeClass?.Name;
            if (!string.Equals(name, "ComponentAttribute", StringComparison.Ordinal)
                && !string.Equals(name, "Component", StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string id)
            {
                return id;
            }
        }

        return null;
    }
}
