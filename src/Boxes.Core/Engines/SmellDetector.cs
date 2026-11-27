using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public static class SmellDetector
{
    /// <summary>
    /// Analyzes enriched C4_v1 telemetry and flags architectural smells specified in Section 3.2:
    /// 1. Bidirectional cycles (A &lt;-&gt; B)
    /// 2. DomainCore / allowExternalInfra=false components referencing InfrastructureAdapter components
    /// 3. High-connascence edges (Execution or Meaning) crossing container boundaries
    /// 4. High temporal Git co-change across container boundaries
    /// </summary>
    public static ImmutableList<ArchitecturalSmell> DetectSmells(
        C4Architecture architecture,
        UnitInterval highCoChangeThreshold)
    {
        var smells = ImmutableList<ArchitecturalSmell>.Empty;
        var rels = architecture.System.Relationships;

        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Relationship smell scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining relationships shrink by one.");

            var rel = rels[i];
            var reverse = ConformanceVerifier.FindRelationship(rels, rel.TargetId, rel.SourceId);

            // 1. Bidirectional cycle (A <-> B)
            if (rel.Telemetry.IsBidirectional || reverse.HasValue)
            {
                smells = smells.Add(new ArchitecturalSmell(
                    SmellKind.BidirectionalCycle,
                    rel.SourceId,
                    rel.TargetId,
                    "Bidirectional dependency cycle detected between '" + rel.SourceId.Value + "' and '" + rel.TargetId.Value + "'.",
                    "Sever one direction or invert dependency via a Port interface or Domain Event."));
            }

            var srcComp = ConformanceVerifier.FindComponent(architecture, rel.SourceId);
            var tgtComp = ConformanceVerifier.FindComponent(architecture, rel.TargetId);
            var srcContainer = ConformanceVerifier.FindContainingContainer(architecture, rel.SourceId);
            var tgtContainer = ConformanceVerifier.FindContainingContainer(architecture, rel.TargetId);

            // 2. Domain referencing Infrastructure
            if (srcComp.HasValue
                && tgtComp.HasValue
                && !srcComp.Value.Rules.AllowExternalInfra
                && tgtComp.Value.Stereotype == ComponentStereotype.InfrastructureAdapter)
            {
                smells = smells.Add(new ArchitecturalSmell(
                    SmellKind.ForbiddenInfrastructureReference,
                    rel.SourceId,
                    rel.TargetId,
                    "Pure component '" + rel.SourceId.Value + "' depends on infrastructure adapter '" + rel.TargetId.Value + "'.",
                    "Apply InvertDependency to define a Port interface inside '" + rel.SourceId.Value + "' implemented by '" + rel.TargetId.Value + "'."));
            }

            bool crossesContainer = srcContainer.HasValue && tgtContainer.HasValue && srcContainer.Value != tgtContainer.Value;

            // 3. High connascence across container boundaries
            if (crossesContainer
                && (rel.Telemetry.ConnascenceLevel == ConnascenceLevel.Execution
                    || rel.Telemetry.ConnascenceLevel == ConnascenceLevel.Meaning))
            {
                smells = smells.Add(new ArchitecturalSmell(
                    SmellKind.HighConnascenceAcrossContainers,
                    rel.SourceId,
                    rel.TargetId,
                    "High connascence edge across containers from '" + rel.SourceId.Value + "' to '" + rel.TargetId.Value + "'.",
                    "Introduce explicit contract records/interfaces in a SharedContract component or decouple via local read-model projection."));
            }

            // 4. High Git temporal co-change across container boundaries
            if (crossesContainer && rel.Telemetry.GitCoChangeScore.Value >= highCoChangeThreshold.Value)
            {
                smells = smells.Add(new ArchitecturalSmell(
                    SmellKind.HighTemporalCoChange,
                    rel.SourceId,
                    rel.TargetId,
                    "High temporal co-change between cross-container components '" + rel.SourceId.Value + "' and '" + rel.TargetId.Value + "'.",
                    "Consider merging cohesive responsibilities or stabilizing the boundary contract."));
            }

            i = i + 1;
        }

        return smells;
    }

    /// <summary>
    /// Computes Martin's CouplingMetrics (Ca, Ce, I) for every component in the architecture.
    /// </summary>
    public static ImmutableList<CouplingMetrics> ComputeAllCouplingMetrics(C4Architecture architecture)
    {
        var metrics = ImmutableList<CouplingMetrics>.Empty;
        var containers = architecture.System.Containers;
        var rels = architecture.System.Relationships;

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var comps = containers[cIdx].Components;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component scan stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components shrink by one.");

                var compId = comps[kIdx].Id;
                var ca = CountIncoming(rels, compId);
                var ce = CountOutgoing(rels, compId);
                metrics = metrics.Add(TelemetryMath.CreateCouplingMetrics(compId, ca, ce));

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        return metrics;
    }

    public static NonNegativeCount CountIncoming(ImmutableList<C4Relationship> rels, ComponentId componentId)
    {
        var count = NonNegativeCount.From(0);
        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Incoming edge scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining edges shrink by one.");

            if (rels[i].TargetId == componentId)
            {
                count = TelemetryMath.IncrementBounded(count);
            }

            i = i + 1;
        }

        return count;
    }

    public static NonNegativeCount CountOutgoing(ImmutableList<C4Relationship> rels, ComponentId componentId)
    {
        var count = NonNegativeCount.From(0);
        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Outgoing edge scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining edges shrink by one.");

            if (rels[i].SourceId == componentId)
            {
                count = TelemetryMath.IncrementBounded(count);
            }

            i = i + 1;
        }

        return count;
    }
}
