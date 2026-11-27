using Verifiable.Contracts;

namespace Boxes.Core.Domain;

public readonly record struct CouplingMetrics(
    ComponentId ComponentId,
    NonNegativeCount AfferentCoupling,
    NonNegativeCount EfferentCoupling,
    UnitInterval Instability)
{
    [Invariant("When efferent coupling is zero, Martin's Instability must be 0; when afferent is zero and efferent is positive, Instability must be 1.")]
    public bool SatisfiesInstabilityBoundaryLaws() =>
        (EfferentCoupling.Value != 0 || Instability.Value == 0m)
        && (AfferentCoupling.Value != 0 || EfferentCoupling.Value == 0 || Instability.Value == 1m);
}

public readonly record struct ArchitecturalSmell(
    SmellKind Kind,
    ComponentId SourceComponentId,
    ComponentId? TargetComponentId,
    string Summary,
    string Recommendation);

public readonly record struct ObservedReference(
    string FilePath,
    PositiveLineNumber Line,
    string EnclosingSymbol,
    string EnclosingNamespace,
    string EnclosingAssembly,
    string? EnclosingMarkerAttribute,
    string TargetSymbol,
    string TargetNamespace,
    string TargetAssembly,
    string? TargetMarkerAttribute,
    AllowedSymbolKind TargetSymbolKind,
    ConnascenceLevel Connascence,
    string CodeSnippet);
