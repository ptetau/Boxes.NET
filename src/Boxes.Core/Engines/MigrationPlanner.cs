using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public static class MigrationPlanner
{
    /// <summary>
    /// Computes deterministic Diff(C4_v1, C4_v2), partitioning structural moves/renames/additions
    /// from non-deterministic severing/inversion obligations.
    /// Produces a MigrationPlan whose execution gate invariant is formally proved by Z3.
    /// </summary>
    public static MigrationPlan ComputeMigrationPlan(
        string planId,
        C4Architecture currentV1,
        C4Architecture targetV2,
        ImmutableList<ObservedReference> observedReferences)
    {
        Spec.Ensures<MigrationPlan>(
            result => result.Obligations.Count != 0 || (result.Status == MigrationPlanStatus.ReadyToExecute && result.UnresolvedCount.Value == 0),
            "A plan with zero unresolved obligations immediately enters ReadyToExecute.");
        Spec.Ensures<MigrationPlan>(
            result => result.Obligations.Count == 0 || (result.Status == MigrationPlanStatus.PendingResolution && result.UnresolvedCount.Value == result.Obligations.Count),
            "A plan with one or more obligations starts in PendingResolution with every obligation counted.");

        var deterministicOps = ImmutableList<DiffOperation>.Empty;
        var obligations = ImmutableList<UnresolvedObligation>.Empty;
        var opCounter = NonNegativeCount.From(0);
        var oblCounter = NonNegativeCount.From(0);

        // 1. Detect MoveComponentToContainer and RenameComponent operations.
        var containersV1 = currentV1.System.Containers;
        var cIdx = 0;
        while (cIdx < containersV1.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containersV1.Count, "V1 container scan stays in bounds.");
            Spec.Decreases(containersV1.Count - cIdx, "Remaining containers shrink by one.");

            var srcContainer = containersV1[cIdx];
            var compsV1 = srcContainer.Components;
            var kIdx = 0;
            while (kIdx < compsV1.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= compsV1.Count, "V1 component scan stays in bounds.");
                Spec.Decreases(compsV1.Count - kIdx, "Remaining components shrink by one.");

                var compV1 = compsV1[kIdx];
                var compV2 = ConformanceVerifier.FindComponent(targetV2, compV1.Id);
                var targetContainerId = ConformanceVerifier.FindContainingContainer(targetV2, compV1.Id);

                if (compV2.HasValue && targetContainerId.HasValue)
                {
                    var oldNs = compV1.Mapping.RootNamespaces.Count > 0 ? compV1.Mapping.RootNamespaces[0].Value : null;
                    var newNs = compV2.Value.Mapping.RootNamespaces.Count > 0 ? compV2.Value.Mapping.RootNamespaces[0].Value : null;

                    if (targetContainerId.Value != srcContainer.Id)
                    {
                        opCounter = TelemetryMath.IncrementBounded(opCounter);
                        deterministicOps = deterministicOps.Add(new DiffOperation(
                            FormatOperationId(opCounter),
                            DiffOperationKind.MoveComponentToContainer,
                            TelemetryMath.ClassifyExecutionMode(DiffOperationKind.MoveComponentToContainer),
                            compV1.Id,
                            null,
                            srcContainer.Id,
                            targetContainerId.Value,
                            compV2.Value.Name.Value,
                            oldNs,
                            newNs,
                            ImmutableList<string>.Empty,
                            "Move component '" + compV1.Id.Value + "' from container '" + srcContainer.Id.Value + "' to '" + targetContainerId.Value.Value + "'."));
                    }
                    else if (compV2.Value.Name != compV1.Name || oldNs != newNs)
                    {
                        opCounter = TelemetryMath.IncrementBounded(opCounter);
                        deterministicOps = deterministicOps.Add(new DiffOperation(
                            FormatOperationId(opCounter),
                            DiffOperationKind.RenameComponent,
                            TelemetryMath.ClassifyExecutionMode(DiffOperationKind.RenameComponent),
                            compV1.Id,
                            null,
                            srcContainer.Id,
                            targetContainerId.Value,
                            compV2.Value.Name.Value,
                            oldNs,
                            newNs,
                            ImmutableList<string>.Empty,
                            "Rename component '" + compV1.Id.Value + "' to '" + compV2.Value.Name.Value + "'."));
                    }
                }

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        // 2. Detect AddRelationship operations (edges present in V2 that were not in V1).
        var relsV2 = targetV2.System.Relationships;
        var r2Idx = 0;
        while (r2Idx < relsV2.Count)
        {
            Spec.LoopInvariant(r2Idx >= 0 && r2Idx <= relsV2.Count, "V2 relationship scan stays in bounds.");
            Spec.Decreases(relsV2.Count - r2Idx, "Remaining V2 relationships shrink by one.");

            var relV2 = relsV2[r2Idx];
            if (!ConformanceVerifier.FindRelationship(currentV1.System.Relationships, relV2.SourceId, relV2.TargetId).HasValue)
            {
                opCounter = TelemetryMath.IncrementBounded(opCounter);
                deterministicOps = deterministicOps.Add(new DiffOperation(
                    FormatOperationId(opCounter),
                    DiffOperationKind.AddRelationship,
                    TelemetryMath.ClassifyExecutionMode(DiffOperationKind.AddRelationship),
                    relV2.SourceId,
                    relV2.TargetId,
                    ConformanceVerifier.FindContainingContainer(targetV2, relV2.SourceId),
                    ConformanceVerifier.FindContainingContainer(targetV2, relV2.TargetId),
                    null,
                    null,
                    null,
                    ImmutableList<string>.Empty,
                    "Add architectural relationship '" + relV2.SourceId.Value + "' -> '" + relV2.TargetId.Value + "'."));
            }

            r2Idx = r2Idx + 1;
        }

        // 3. Detect SeverRelationship and InvertDependency obligations (edges in V1 removed in V2).
        var relsV1 = currentV1.System.Relationships;
        var r1Idx = 0;
        while (r1Idx < relsV1.Count)
        {
            Spec.LoopInvariant(
                r1Idx >= 0 && r1Idx <= relsV1.Count && oblCounter.Value == obligations.Count,
                "Obligation counter stays synchronized with emitted obligations.");
            Spec.Decreases(relsV1.Count - r1Idx, "Remaining V1 relationships shrink by one.");

            var relV1 = relsV1[r1Idx];
            bool keptInV2 = ConformanceVerifier.FindRelationship(relsV2, relV1.SourceId, relV1.TargetId).HasValue;
            if (!keptInV2 && oblCounter.Value < 10_000_000)
            {
                bool reverseAddedInV2 =
                    ConformanceVerifier.FindRelationship(relsV2, relV1.TargetId, relV1.SourceId).HasValue
                    && !ConformanceVerifier.FindRelationship(relsV1, relV1.TargetId, relV1.SourceId).HasValue;

                var reasonKind = reverseAddedInV2
                    ? DiffOperationKind.InvertDependency
                    : DiffOperationKind.SeverRelationship;

                if (reverseAddedInV2)
                {
                    opCounter = TelemetryMath.IncrementBounded(opCounter);
                    deterministicOps = deterministicOps.Add(new DiffOperation(
                        FormatOperationId(opCounter),
                        DiffOperationKind.InvertDependency,
                        TelemetryMath.ClassifyExecutionMode(DiffOperationKind.InvertDependency),
                        relV1.SourceId,
                        relV1.TargetId,
                        ConformanceVerifier.FindContainingContainer(targetV2, relV1.SourceId),
                        ConformanceVerifier.FindContainingContainer(targetV2, relV1.TargetId),
                        null,
                        null,
                        null,
                        ImmutableList<string>.Empty,
                        "Invert dependency '" + relV1.SourceId.Value + "' -> '" + relV1.TargetId.Value + "' into Port interface in '" + relV1.SourceId.Value + "'."));
                }

                var sites = CollectViolationSites(currentV1, observedReferences, relV1.SourceId, relV1.TargetId);
                oblCounter = NonNegativeCount.From(oblCounter.Value + 1);
                obligations = obligations.Add(new UnresolvedObligation(
                    FormatObligationId(oblCounter),
                    relV1.SourceId,
                    relV1.TargetId,
                    reasonKind,
                    sites,
                    null,
                    null));
            }

            r1Idx = r1Idx + 1;
        }

        var initialStatus = obligations.Count == 0
            ? MigrationPlanStatus.ReadyToExecute
            : MigrationPlanStatus.PendingResolution;

        return new MigrationPlan(
            planId,
            currentV1.Version,
            targetV2.Version,
            initialStatus,
            oblCounter,
            deterministicOps,
            obligations,
            targetV2);
    }

    /// <summary>
    /// Attaches a compiled ResolutionPromptPackage to an obligation and advances the state machine:
    /// transitions PendingResolution -&gt; ReadyToExecute once the last unresolved obligation is bound.
    /// </summary>
    public static Result<MigrationPlan, ArchitectureError> AttachResolutionPrompt(
        MigrationPlan plan,
        ResolutionPromptPackage promptPackage)
    {
        Spec.Ensures<Result<MigrationPlan, ArchitectureError>>(
            result => !result.IsSuccess
                      || (result.Value.Status != MigrationPlanStatus.ReadyToExecute || result.Value.UnresolvedCount.Value == 0),
            "AttachResolutionPrompt only promotes a plan to ReadyToExecute when zero obligations remain unresolved.");

        if (plan.Status == MigrationPlanStatus.Verified)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidStateTransition,
                    "Cannot attach prompts to an already Verified migration plan."));
        }

        var obligations = plan.Obligations;
        var updated = ImmutableList<UnresolvedObligation>.Empty;
        bool found = false;
        bool wasUnresolved = false;

        var i = 0;
        while (i < obligations.Count)
        {
            Spec.LoopInvariant(
                i >= 0 && i <= obligations.Count && updated.Count == i,
                "Obligation replacement preserves list length.");
            Spec.Decreases(obligations.Count - i, "Remaining obligations shrink by one.");

            var obl = obligations[i];
            if (obl.Id == promptPackage.ObligationId)
            {
                found = true;
                wasUnresolved = !obl.IsResolved;
                updated = updated.Add(obl with { ResolutionPrompt = promptPackage });
            }
            else
            {
                updated = updated.Add(obl);
            }

            i = i + 1;
        }

        if (!found)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Obligation '" + promptPackage.ObligationId.Value + "' was not found in plan '" + plan.PlanId + "'."));
        }

        var nextUnresolvedVal = wasUnresolved && plan.UnresolvedCount.Value > 0
            ? plan.UnresolvedCount.Value - 1
            : plan.UnresolvedCount.Value;

        var nextUnresolved = NonNegativeCount.From(nextUnresolvedVal);
        var nextStatus = nextUnresolved.Value == 0
            ? MigrationPlanStatus.ReadyToExecute
            : MigrationPlanStatus.PendingResolution;

        return Result<MigrationPlan, ArchitectureError>.Ok(
            plan with
            {
                Status = nextStatus,
                UnresolvedCount = nextUnresolved,
                Obligations = updated
            });
    }

    /// <summary>
    /// Attaches an extracted Minimal AST Context Slice to an obligation without altering resolution status.
    /// </summary>
    public static Result<MigrationPlan, ArchitectureError> AttachContextSlice(
        MigrationPlan plan,
        ObligationId obligationId,
        AstContextSlice contextSlice)
    {
        var obligations = plan.Obligations;
        var updated = ImmutableList<UnresolvedObligation>.Empty;
        bool found = false;

        var i = 0;
        while (i < obligations.Count)
        {
            Spec.LoopInvariant(
                i >= 0 && i <= obligations.Count && updated.Count == i,
                "Context slice update preserves obligation count.");
            Spec.Decreases(obligations.Count - i, "Remaining obligations shrink by one.");

            var obl = obligations[i];
            if (obl.Id == obligationId)
            {
                found = true;
                updated = updated.Add(obl with { ContextSlice = contextSlice });
            }
            else
            {
                updated = updated.Add(obl);
            }

            i = i + 1;
        }

        if (!found)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Obligation '" + obligationId.Value + "' was not found."));
        }

        return Result<MigrationPlan, ArchitectureError>.Ok(plan with { Obligations = updated });
    }

    /// <summary>
    /// Enforces the gated execution invariant: blocks disk mutation unless Status == ReadyToExecute
    /// and UnresolvedCount == 0. Returns a [MustConsume] PendingVerificationGate linear token.
    /// </summary>
    public static Result<PendingVerificationGate, ArchitectureError> BeginExecution(MigrationPlan plan)
    {
        Spec.Ensures<Result<PendingVerificationGate, ArchitectureError>>(
            result => !result.IsSuccess || (plan.Status == MigrationPlanStatus.ReadyToExecute && plan.UnresolvedCount.Value == 0),
            "Execution gate only opens when MigrationPlan is ReadyToExecute with zero unresolved obligations.");

        if (plan.Status != MigrationPlanStatus.ReadyToExecute || plan.UnresolvedCount.Value > 0)
        {
            return Result<PendingVerificationGate, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.UnresolvedObligationsRemaining,
                    "MigrationPlan '" + plan.PlanId + "' is blocked: status must be ReadyToExecute with zero unresolved obligations."));
        }

        var detCount = plan.DeterministicOperations.Count <= 10_000_000
            ? NonNegativeCount.From(plan.DeterministicOperations.Count)
            : NonNegativeCount.From(10_000_000);
        var oblCount = plan.Obligations.Count <= 10_000_000
            ? NonNegativeCount.From(plan.Obligations.Count)
            : NonNegativeCount.From(10_000_000);

        return Result<PendingVerificationGate, ArchitectureError>.Ok(
            new PendingVerificationGate(plan.PlanId, plan.ToVersion, detCount, oblCount));
    }

    /// <summary>
    /// Terminal linear sink consuming PendingVerificationGate once post-condition C4 verification completes.
    /// Transitions plan ReadyToExecute -&gt; Verified if and only if postReport.IsConformant is true.
    /// </summary>
    [ConsumesObligation]
    public static Result<MigrationPlan, ArchitectureError> CompleteVerification(
        MigrationPlan plan,
        PendingVerificationGate gate,
        VerificationReport postConditionReport)
    {
        Spec.Ensures<Result<MigrationPlan, ArchitectureError>>(
            result => !result.IsSuccess || (result.Value.Status == MigrationPlanStatus.Verified && postConditionReport.IsConformant),
            "A plan reaches Verified if and only if post-condition C4 verification passed with zero errors.");

        if (gate.PlanId != plan.PlanId)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidStateTransition,
                    "Verification gate token does not match MigrationPlan ID."));
        }

        if (plan.Status != MigrationPlanStatus.ReadyToExecute || plan.UnresolvedCount.Value != 0)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidStateTransition,
                    "Only a ReadyToExecute plan with zero unresolved obligations can transition to Verified."));
        }

        if (!postConditionReport.IsConformant)
        {
            return Result<MigrationPlan, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidStateTransition,
                    "Post-condition C4 verification failed; plan cannot transition to Verified."));
        }

        return Result<MigrationPlan, ArchitectureError>.Ok(
            plan with { Status = MigrationPlanStatus.Verified });
    }

    public static ImmutableList<ViolationSite> CollectViolationSites(
        C4Architecture currentV1,
        ImmutableList<ObservedReference> observedReferences,
        ComponentId sourceId,
        ComponentId targetId)
    {
        var sites = ImmutableList<ViolationSite>.Empty;
        var i = 0;
        while (i < observedReferences.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= observedReferences.Count, "Violation site scan stays in bounds.");
            Spec.Decreases(observedReferences.Count - i, "Remaining observed references shrink by one.");

            var obs = observedReferences[i];
            var src = SymbolResolver.ResolveSymbol(currentV1, obs.EnclosingAssembly, obs.EnclosingNamespace, obs.EnclosingMarkerAttribute);
            var tgt = SymbolResolver.ResolveSymbol(currentV1, obs.TargetAssembly, obs.TargetNamespace, obs.TargetMarkerAttribute);

            if (src.IsMapped && tgt.IsMapped && src.ComponentId!.Value == sourceId && tgt.ComponentId!.Value == targetId)
            {
                sites = sites.Add(new ViolationSite(
                    obs.FilePath,
                    obs.Line,
                    obs.EnclosingSymbol,
                    obs.TargetSymbol,
                    obs.TargetSymbolKind,
                    obs.Connascence,
                    obs.CodeSnippet));
            }

            i = i + 1;
        }

        return sites;
    }

    [PureAxiom]
    private static string FormatOperationId(NonNegativeCount index) =>
        "op-" + index.Value.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);

    [PureAxiom]
    private static ObligationId FormatObligationId(NonNegativeCount index) =>
        ObligationId.From("obl-" + index.Value.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
}
