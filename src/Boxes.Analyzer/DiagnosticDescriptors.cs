using Microsoft.CodeAnalysis;

namespace Boxes.Analyzer;

public static class DiagnosticDescriptors
{
    public const string Category = "Boxes.Architecture";

    public static readonly DiagnosticDescriptor IllegalCrossComponentDependency = new(
        id: "C4ARCH001",
        title: "Illegal cross-component dependency",
        messageFormat: "Component '{0}' cannot reference symbol '{1}' in component '{2}' because no relationship '{0}' -> '{2}' is declared in architecture.rules.json. Fix: Remove the dependency, introduce a contract/port, or declare '{0}' -> '{2}' via `c4 mutate`.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Every cross-component dependency must be explicitly declared in the canonical C4 architecture.");

    public static readonly DiagnosticDescriptor IllegalSymbolKindAcrossEdge = new(
        id: "C4ARCH002",
        title: "Illegal symbol kind across valid architectural edge",
        messageFormat: "Component '{0}' references '{1}' ({2}) in component '{3}', which violates allowedSymbolKinds [{4}] for this relationship. Fix: Depend on an allowed contract kind ([{4}]) in '{3}' instead of a concrete '{2}'.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Cross-component edges may restrict referenced symbols to contract kinds such as Interface, Record, or Enum.");

    public static readonly DiagnosticDescriptor UnmappedArchitecturalSymbol = new(
        id: "C4ARCH003",
        title: "Unmapped architectural symbol",
        messageFormat: "Type '{0}' in architectural assembly '{1}' (namespace '{2}') matches no C4 component namespace or [Component] attribute. Fix: Move '{0}' into a declared component namespace or annotate it with [Component(\"cmp-id\")].",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Every type inside an assembly mapped to a C4 container should belong to a declared C4 component.");

    public static readonly DiagnosticDescriptor ForbiddenInfrastructureDependency = new(
        id: "C4ARCH004",
        title: "Forbidden infrastructure dependency",
        messageFormat: "Component '{0}' forbids external infrastructure or target stereotype violation when referencing '{1}' ({2}). Fix: Extract a Port interface in '{0}' and implement it inside an InfrastructureAdapter component (run `c4 explain --code C4ARCH004`).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Components with allowExternalInfra=false or restricted allowedStereotypeTargets cannot depend on banned infrastructure namespaces or disallowed stereotypes.");
}
