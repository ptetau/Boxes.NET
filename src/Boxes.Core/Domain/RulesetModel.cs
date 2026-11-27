using System.Collections.Immutable;
using Verifiable.Contracts;

namespace Boxes.Core.Domain;

public readonly record struct CompiledComponentRule(
    ComponentId ComponentId,
    ContainerId ContainerId,
    AssemblyNameId AssemblyName,
    ImmutableList<NamespacePrefix> RootNamespaces,
    string? MarkerAttribute,
    ComponentStereotype Stereotype,
    bool AllowExternalInfra,
    ImmutableList<ComponentStereotype> AllowedStereotypeTargets);

public readonly record struct CompiledEdgeRule(
    RelationshipId RelationshipId,
    ComponentId SourceId,
    ComponentId TargetId,
    ImmutableList<AllowedSymbolKind> AllowedSymbolKinds);

public readonly record struct CompiledRuleset(
    SchemaVersion Version,
    SystemId SystemId,
    ImmutableList<CompiledComponentRule> Components,
    ImmutableList<CompiledEdgeRule> AllowedEdges,
    ImmutableList<string> ForbiddenInfraPrefixes);

public readonly record struct VerificationFinding(
    ArchitectureDiagnosticId DiagnosticId,
    bool IsError,
    ComponentId? SourceComponentId,
    ComponentId? TargetComponentId,
    string SymbolName,
    string FilePath,
    PositiveLineNumber Line,
    string Message);

public readonly record struct VerificationReport(
    bool IsConformant,
    NonNegativeCount ErrorCount,
    NonNegativeCount WarningCount,
    ImmutableList<VerificationFinding> Findings)
{
    [Invariant("A codebase is conformant if and only if zero error-level architectural violations exist.")]
    public bool IsConformantConsistent() => IsConformant == (ErrorCount.Value == 0);
}

public readonly record struct ScopeValidationReport(
    bool IsValid,
    ImmutableList<string> OutOfScopeFiles)
{
    [Invariant("File scope validation passes if and only if zero out-of-scope files were modified.")]
    public bool IsScopeConsistent() => IsValid == (OutOfScopeFiles.Count == 0);
}
