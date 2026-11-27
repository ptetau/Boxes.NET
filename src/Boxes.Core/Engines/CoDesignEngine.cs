using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public static class CoDesignEngine
{
    /// <summary>
    /// Adds a new component to an existing container. Rejects duplicate component IDs or missing containers.
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> AddComponent(
        C4Architecture architecture,
        ContainerId targetContainerId,
        C4Component component)
    {
        if (ConformanceVerifier.FindComponent(architecture, component.Id).HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.DuplicateId,
                    "Component '" + component.Id.Value + "' already exists in the architecture."));
        }

        var containers = architecture.System.Containers;
        var updatedContainers = ImmutableList<C4Container>.Empty;
        bool foundContainer = false;

        var i = 0;
        while (i < containers.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= containers.Count, "Container update index stays in bounds.");
            Spec.Decreases(containers.Count - i, "Remaining containers shrink by one.");

            var c = containers[i];
            if (c.Id == targetContainerId)
            {
                foundContainer = true;
                updatedContainers = updatedContainers.Add(c with { Components = c.Components.Add(component) });
            }
            else
            {
                updatedContainers = updatedContainers.Add(c);
            }

            i = i + 1;
        }

        if (!foundContainer)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Container '" + targetContainerId.Value + "' does not exist."));
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with { System = architecture.System with { Containers = updatedContainers } });
    }

    /// <summary>
    /// Renames a component's display name and optionally replaces its primary root namespace.
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> RenameComponent(
        C4Architecture architecture,
        ComponentId componentId,
        DisplayName newName,
        NamespacePrefix? newRootNamespace)
    {
        var containers = architecture.System.Containers;
        var updatedContainers = ImmutableList<C4Container>.Empty;
        bool found = false;

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var container = containers[cIdx];
            var comps = container.Components;
            var updatedComps = ImmutableList<C4Component>.Empty;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component scan stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components shrink by one.");

                var comp = comps[kIdx];
                if (comp.Id == componentId)
                {
                    found = true;
                    var nextMapping = newRootNamespace.HasValue
                        ? comp.Mapping with { RootNamespaces = ImmutableList.Create(newRootNamespace.Value) }
                        : comp.Mapping;
                    updatedComps = updatedComps.Add(comp with { Name = newName, Mapping = nextMapping });
                }
                else
                {
                    updatedComps = updatedComps.Add(comp);
                }

                kIdx = kIdx + 1;
            }

            updatedContainers = updatedContainers.Add(container with { Components = updatedComps });
            cIdx = cIdx + 1;
        }

        if (!found)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Component '" + componentId.Value + "' was not found."));
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with { System = architecture.System with { Containers = updatedContainers } });
    }

    /// <summary>
    /// Moves an existing component from its current container into <paramref name="targetContainerId"/>.
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> MoveComponent(
        C4Architecture architecture,
        ComponentId componentId,
        ContainerId targetContainerId,
        NamespacePrefix? newRootNamespace)
    {
        var existingComp = ConformanceVerifier.FindComponent(architecture, componentId);
        if (!existingComp.HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Component '" + componentId.Value + "' was not found."));
        }

        var movedComp = newRootNamespace.HasValue
            ? existingComp.Value with
            {
                Mapping = existingComp.Value.Mapping with
                {
                    RootNamespaces = ImmutableList.Create(newRootNamespace.Value)
                }
            }
            : existingComp.Value;

        var containers = architecture.System.Containers;
        var updatedContainers = ImmutableList<C4Container>.Empty;
        bool foundTarget = false;

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var container = containers[cIdx];
            var filtered = RemoveComponentFromList(container.Components, componentId);
            if (container.Id == targetContainerId)
            {
                foundTarget = true;
                filtered = filtered.Add(movedComp);
            }

            updatedContainers = updatedContainers.Add(container with { Components = filtered });
            cIdx = cIdx + 1;
        }

        if (!foundTarget)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Target container '" + targetContainerId.Value + "' was not found."));
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with { System = architecture.System with { Containers = updatedContainers } });
    }

    /// <summary>
    /// Splits an existing component by introducing a new sibling component in the same container
    /// (carrying the newly carved namespace prefix and rules).
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> SplitComponent(
        C4Architecture architecture,
        ComponentId sourceComponentId,
        C4Component extractedComponent)
    {
        var containingContainer = ConformanceVerifier.FindContainingContainer(architecture, sourceComponentId);
        if (!containingContainer.HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Source component '" + sourceComponentId.Value + "' was not found."));
        }

        return AddComponent(architecture, containingContainer.Value, extractedComponent);
    }

    /// <summary>
    /// Merges <paramref name="absorbedComponentId"/> into <paramref name="survivingComponentId"/>,
    /// combining root namespaces and rewiring all relationships while dropping self-edges.
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> MergeComponents(
        C4Architecture architecture,
        ComponentId survivingComponentId,
        ComponentId absorbedComponentId)
    {
        if (survivingComponentId == absorbedComponentId)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidInput,
                    "Cannot merge a component into itself."));
        }

        var survivor = ConformanceVerifier.FindComponent(architecture, survivingComponentId);
        var absorbed = ConformanceVerifier.FindComponent(architecture, absorbedComponentId);
        if (!survivor.HasValue || !absorbed.HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Both surviving and absorbed components must exist."));
        }

        var mergedNamespaces = MergeNamespaceLists(
            survivor.Value.Mapping.RootNamespaces,
            absorbed.Value.Mapping.RootNamespaces);

        var updatedSurvivor = survivor.Value with
        {
            Mapping = survivor.Value.Mapping with { RootNamespaces = mergedNamespaces }
        };

        var containers = architecture.System.Containers;
        var updatedContainers = ImmutableList<C4Container>.Empty;
        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var container = containers[cIdx];
            var nextComps = ImmutableList<C4Component>.Empty;
            var kIdx = 0;
            while (kIdx < container.Components.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= container.Components.Count, "Component scan stays in bounds.");
                Spec.Decreases(container.Components.Count - kIdx, "Remaining components shrink by one.");

                var comp = container.Components[kIdx];
                if (comp.Id == survivingComponentId)
                {
                    nextComps = nextComps.Add(updatedSurvivor);
                }
                else if (comp.Id != absorbedComponentId)
                {
                    nextComps = nextComps.Add(comp);
                }

                kIdx = kIdx + 1;
            }

            updatedContainers = updatedContainers.Add(container with { Components = nextComps });
            cIdx = cIdx + 1;
        }

        // Rewire relationships pointing to/from absorbedComponentId to survivingComponentId, dropping self-edges and duplicates.
        var rels = architecture.System.Relationships;
        var updatedRels = ImmutableList<C4Relationship>.Empty;
        var rIdx = 0;
        while (rIdx < rels.Count)
        {
            Spec.LoopInvariant(rIdx >= 0 && rIdx <= rels.Count, "Relationship rewire index stays in bounds.");
            Spec.Decreases(rels.Count - rIdx, "Remaining relationships shrink by one.");

            var rel = rels[rIdx];
            var newSrc = rel.SourceId == absorbedComponentId ? survivingComponentId : rel.SourceId;
            var newTgt = rel.TargetId == absorbedComponentId ? survivingComponentId : rel.TargetId;

            if (newSrc != newTgt && !ConformanceVerifier.FindRelationship(updatedRels, newSrc, newTgt).HasValue)
            {
                updatedRels = updatedRels.Add(new C4Relationship(
                    rel.Id,
                    newSrc,
                    newTgt,
                    rel.Protocol,
                    rel.AllowedSymbolKinds,
                    rel.Telemetry));
            }

            rIdx = rIdx + 1;
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with
            {
                System = architecture.System with
                {
                    Containers = updatedContainers,
                    Relationships = updatedRels
                }
            });
    }

    /// <summary>
    /// Declares a new directed relationship A -&gt; B. Rejects self-edges, missing endpoints, or duplicate edges.
    /// </summary>
    [InboundPort]
    public static Result<C4Architecture, ArchitectureError> AddRelationship(
        C4Architecture architecture,
        RelationshipId id,
        ComponentId sourceId,
        ComponentId targetId,
        string protocol,
        ImmutableList<AllowedSymbolKind> allowedSymbolKinds)
    {
        if (sourceId == targetId)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.SelfRelationshipNotAllowed,
                    "Component '" + sourceId.Value + "' cannot declare a relationship to itself."));
        }

        if (!ConformanceVerifier.FindComponent(architecture, sourceId).HasValue
            || !ConformanceVerifier.FindComponent(architecture, targetId).HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Both source '" + sourceId.Value + "' and target '" + targetId.Value + "' components must exist."));
        }

        if (ConformanceVerifier.FindRelationship(architecture.System.Relationships, sourceId, targetId).HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.DuplicateId,
                    "Relationship '" + sourceId.Value + "' -> '" + targetId.Value + "' already exists."));
        }

        var zeroTelemetry = new RelationshipTelemetry(
            NonNegativeCount.From(0),
            ConnascenceLevel.Name,
            false,
            UnitInterval.From(0m));

        var newRel = new C4Relationship(
            id,
            sourceId,
            targetId,
            protocol,
            allowedSymbolKinds,
            zeroTelemetry);

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with
            {
                System = architecture.System with
                {
                    Relationships = architecture.System.Relationships.Add(newRel)
                }
            });
    }

    /// <summary>
    /// Severs an existing directed relationship A -&gt; B.
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> SeverRelationship(
        C4Architecture architecture,
        ComponentId sourceId,
        ComponentId targetId)
    {
        var rels = architecture.System.Relationships;
        var nextRels = ImmutableList<C4Relationship>.Empty;
        bool removed = false;

        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Relationship removal scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining relationships shrink by one.");

            var rel = rels[i];
            if (rel.SourceId == sourceId && rel.TargetId == targetId)
            {
                removed = true;
            }
            else if (rel.SourceId == targetId && rel.TargetId == sourceId && rel.Telemetry.IsBidirectional)
            {
                nextRels = nextRels.Add(rel with { Telemetry = rel.Telemetry with { IsBidirectional = false } });
            }
            else
            {
                nextRels = nextRels.Add(rel);
            }

            i = i + 1;
        }

        if (!removed)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Relationship '" + sourceId.Value + "' -> '" + targetId.Value + "' does not exist."));
        }

        return Result<C4Architecture, ArchitectureError>.Ok(
            architecture with { System = architecture.System with { Relationships = nextRels } });
    }

    /// <summary>
    /// Inverts an existing dependency A -&gt; B into B -&gt; A (typically backed by a Port interface in A).
    /// </summary>
    public static Result<C4Architecture, ArchitectureError> InvertDependency(
        C4Architecture architecture,
        ComponentId sourceId,
        ComponentId targetId,
        RelationshipId invertedRelationshipId)
    {
        var existing = ConformanceVerifier.FindRelationship(architecture.System.Relationships, sourceId, targetId);
        if (!existing.HasValue)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.NotFound,
                    "Relationship '" + sourceId.Value + "' -> '" + targetId.Value + "' does not exist to invert."));
        }

        var severed = SeverRelationship(architecture, sourceId, targetId);
        if (!severed.IsSuccess)
        {
            return severed;
        }

        // If B -> A already exists, inverting removes A -> B leaving only B -> A.
        if (ConformanceVerifier.FindRelationship(severed.Value.System.Relationships, targetId, sourceId).HasValue)
        {
            return severed;
        }

        var contractKinds = ImmutableList.Create(
            AllowedSymbolKind.Interface,
            AllowedSymbolKind.Record,
            AllowedSymbolKind.Enum);

        return AddRelationship(
            severed.Value,
            invertedRelationshipId,
            targetId,
            sourceId,
            existing.Value.Protocol,
            contractKinds);
    }

    /// <summary>
    /// Computes a live in-memory blast-radius preview comparing C4_v1 against draft C4_v2.
    /// </summary>
    public static BlastRadiusPreview ComputeBlastRadius(
        C4Architecture currentV1,
        C4Architecture draftV2,
        ImmutableList<ObservedReference> observedReferences)
    {
        var deterministicMoves = NonNegativeCount.From(0);
        var severedEdges = NonNegativeCount.From(0);
        var affectedCallSites = NonNegativeCount.From(0);
        var unresolvedObligations = NonNegativeCount.From(0);

        // Count moved or renamed components.
        var containers = currentV1.System.Containers;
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

                var compV1 = comps[kIdx];
                var compV2 = ConformanceVerifier.FindComponent(draftV2, compV1.Id);
                var containerV2 = ConformanceVerifier.FindContainingContainer(draftV2, compV1.Id);
                if (compV2.HasValue && containerV2.HasValue)
                {
                    bool movedContainer = containerV2.Value != containers[cIdx].Id;
                    bool renamed = compV2.Value.Name != compV1.Name
                                   || !SamePrimaryNamespace(compV1.Mapping.RootNamespaces, compV2.Value.Mapping.RootNamespaces);
                    if (movedContainer || renamed)
                    {
                        deterministicMoves = TelemetryMath.IncrementBounded(deterministicMoves);
                    }
                }

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        // Count severed / inverted edges and exact affected C# call sites.
        var relsV1 = currentV1.System.Relationships;
        var rIdx = 0;
        while (rIdx < relsV1.Count)
        {
            Spec.LoopInvariant(rIdx >= 0 && rIdx <= relsV1.Count, "Relationship diff scan stays in bounds.");
            Spec.Decreases(relsV1.Count - rIdx, "Remaining relationships shrink by one.");

            var rel = relsV1[rIdx];
            var existsInV2 = ConformanceVerifier.FindRelationship(draftV2.System.Relationships, rel.SourceId, rel.TargetId);
            if (!existsInV2.HasValue)
            {
                severedEdges = TelemetryMath.IncrementBounded(severedEdges);
                unresolvedObligations = TelemetryMath.IncrementBounded(unresolvedObligations);

                var siteCount = CountObservedCallSites(currentV1, observedReferences, rel.SourceId, rel.TargetId);
                var effectiveCount = siteCount.Value > 0 ? siteCount : rel.Telemetry.CallSiteCount;
                affectedCallSites = TelemetryMath.AddBounded(affectedCallSites, effectiveCount);
            }

            rIdx = rIdx + 1;
        }

        return new BlastRadiusPreview(
            deterministicMoves,
            severedEdges,
            affectedCallSites,
            unresolvedObligations);
    }

    public static NonNegativeCount CountObservedCallSites(
        C4Architecture architecture,
        ImmutableList<ObservedReference> observedReferences,
        ComponentId sourceId,
        ComponentId targetId)
    {
        var count = NonNegativeCount.From(0);
        var i = 0;
        while (i < observedReferences.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= observedReferences.Count, "Call site scan stays in bounds.");
            Spec.Decreases(observedReferences.Count - i, "Remaining call sites shrink by one.");

            var obs = observedReferences[i];
            var src = SymbolResolver.ResolveSymbol(architecture, obs.EnclosingAssembly, obs.EnclosingNamespace, obs.EnclosingMarkerAttribute);
            var tgt = SymbolResolver.ResolveSymbol(architecture, obs.TargetAssembly, obs.TargetNamespace, obs.TargetMarkerAttribute);
            if (src.IsMapped && tgt.IsMapped && src.ComponentId!.Value == sourceId && tgt.ComponentId!.Value == targetId)
            {
                count = TelemetryMath.IncrementBounded(count);
            }

            i = i + 1;
        }

        return count;
    }

    private static bool SamePrimaryNamespace(
        ImmutableList<NamespacePrefix> left,
        ImmutableList<NamespacePrefix> right)
    {
        if (left.Count == 0 && right.Count == 0)
        {
            return true;
        }

        if (left.Count == 0 || right.Count == 0)
        {
            return false;
        }

        return left[0] == right[0];
    }

    private static ImmutableList<C4Component> RemoveComponentFromList(
        ImmutableList<C4Component> comps,
        ComponentId componentId)
    {
        var result = ImmutableList<C4Component>.Empty;
        var i = 0;
        while (i < comps.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= comps.Count, "Component removal scan stays in bounds.");
            Spec.Decreases(comps.Count - i, "Remaining components shrink by one.");

            if (comps[i].Id != componentId)
            {
                result = result.Add(comps[i]);
            }

            i = i + 1;
        }

        return result;
    }

    private static ImmutableList<NamespacePrefix> MergeNamespaceLists(
        ImmutableList<NamespacePrefix> left,
        ImmutableList<NamespacePrefix> right)
    {
        var result = left;
        var i = 0;
        while (i < right.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= right.Count, "Namespace merge index stays in bounds.");
            Spec.Decreases(right.Count - i, "Remaining namespaces shrink by one.");

            var ns = right[i];
            if (!ContainsNamespace(result, ns))
            {
                result = result.Add(ns);
            }

            i = i + 1;
        }

        return result;
    }

    private static bool ContainsNamespace(
        ImmutableList<NamespacePrefix> list,
        NamespacePrefix target)
    {
        var i = 0;
        while (i < list.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= list.Count, "Namespace search stays in bounds.");
            Spec.Decreases(list.Count - i, "Remaining namespaces shrink by one.");

            if (list[i] == target)
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }
}
