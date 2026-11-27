using System.Collections.Immutable;
using Verifiable.Contracts;

namespace Boxes.Core.Domain;

public readonly record struct DiffOperation(
    string OperationId,
    DiffOperationKind Kind,
    ExecutionMode Mode,
    ComponentId PrimaryComponentId,
    ComponentId? TargetComponentId,
    ContainerId? SourceContainerId,
    ContainerId? TargetContainerId,
    string? NewName,
    string? OldNamespace,
    string? NewNamespace,
    ImmutableList<string> AssignedTypeNames,
    string Summary);

public readonly record struct ViolationSite(
    string FilePath,
    PositiveLineNumber Line,
    string CallerSymbol,
    string TargetSymbol,
    AllowedSymbolKind TargetSymbolKind,
    ConnascenceLevel Connascence,
    string Snippet);

public readonly record struct AstContextSlice(
    string CallerMethodBody,
    string TargetSymbolSignature,
    ImmutableList<string> InputOutputTypes,
    ImmutableList<string> DataFlowReads,
    ImmutableList<string> DataFlowWrites);

public readonly record struct ScaffoldContract(
    ComponentId TargetComponentId,
    AllowedSymbolKind Kind,
    string Name,
    string Definition);

public readonly record struct ResolutionPromptPackage(
    ObligationId ObligationId,
    DecouplingPattern Pattern,
    ImmutableList<ScaffoldContract> ScaffoldContracts,
    ImmutableList<string> ScopedFiles,
    ImmutableList<string> ForbiddenNamespaces,
    string ExecutionPrompt);

public readonly record struct UnresolvedObligation(
    ObligationId Id,
    ComponentId SourceComponentId,
    ComponentId TargetComponentId,
    DiffOperationKind ReasonKind,
    ImmutableList<ViolationSite> ViolationSites,
    AstContextSlice? ContextSlice,
    ResolutionPromptPackage? ResolutionPrompt)
{
    public bool IsResolved => ResolutionPrompt.HasValue;
}

public readonly record struct MigrationPlan(
    string PlanId,
    SchemaVersion FromVersion,
    SchemaVersion ToVersion,
    MigrationPlanStatus Status,
    NonNegativeCount UnresolvedCount,
    ImmutableList<DiffOperation> DeterministicOperations,
    ImmutableList<UnresolvedObligation> Obligations,
    C4Architecture TargetArchitecture)
{
    [Invariant("A MigrationPlan can never be ReadyToExecute or Verified while any UnresolvedObligation remains open, and UnresolvedCount never exceeds Obligations.Count.")]
    public bool RespectsExecutionGate() =>
        UnresolvedCount.Value <= Obligations.Count
        && ((Status != MigrationPlanStatus.ReadyToExecute && Status != MigrationPlanStatus.Verified)
            || UnresolvedCount.Value == 0);
}

/// <summary>
/// Linear obligation token issued when executing a ReadyToExecute MigrationPlan.
/// Compile-time linear analysis (VER007) ensures the runner either completes post-condition verification
/// via a [ConsumesObligation] sink or explicitly discards the token on rollback.
/// </summary>
[MustConsume]
public readonly record struct PendingVerificationGate(
    string PlanId,
    SchemaVersion TargetVersion,
    NonNegativeCount DeterministicOperationCount,
    NonNegativeCount ObligationCount);

public readonly record struct BlastRadiusPreview(
    NonNegativeCount DeterministicMoveCount,
    NonNegativeCount SeveredEdgeCount,
    NonNegativeCount AffectedCallSiteCount,
    NonNegativeCount UnresolvedObligationCount);
