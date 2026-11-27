using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public static class ConformanceVerifier
{
    /// <summary>
    /// Verifies observed Roslyn symbol references against a canonical C4 architecture baseline.
    /// Produces C4ARCH001 (illegal edge), C4ARCH002 (illegal symbol kind),
    /// C4ARCH003 (unmapped architectural symbol), and C4ARCH004 (forbidden infrastructure reference).
    /// </summary>
    public static VerificationReport VerifyReferences(
        C4Architecture baseline,
        ImmutableList<ObservedReference> observedReferences,
        ImmutableList<string> forbiddenInfraPrefixes)
    {
        Spec.Ensures<VerificationReport>(
            result => result.IsConformant == (result.ErrorCount.Value == 0),
            "Verification passes if and only if zero error-level architectural violations are discovered.");

        var findings = ImmutableList<VerificationFinding>.Empty;
        var errorCount = NonNegativeCount.From(0);
        var warningCount = NonNegativeCount.From(0);

        var i = 0;
        while (i < observedReferences.Count)
        {
            Spec.LoopInvariant(
                i >= 0 && i <= observedReferences.Count,
                "Reference verification index remains within observed reference list bounds.");
            Spec.Decreases(observedReferences.Count - i, "Remaining references decrease by one per iteration.");

            var obs = observedReferences[i];
            var sourceRes = SymbolResolver.ResolveSymbol(
                baseline,
                obs.EnclosingAssembly,
                obs.EnclosingNamespace,
                obs.EnclosingMarkerAttribute);

            if (!sourceRes.IsMapped)
            {
                if (SymbolResolver.IsArchitecturalAssembly(baseline, obs.EnclosingAssembly))
                {
                    findings = findings.Add(new VerificationFinding(
                        ArchitectureDiagnosticId.C4ARCH003,
                        false,
                        null,
                        null,
                        obs.EnclosingSymbol,
                        obs.FilePath,
                        obs.Line,
                        "Unmapped architectural symbol '" + obs.EnclosingSymbol + "' in assembly '" + obs.EnclosingAssembly + "'."));
                    warningCount = TelemetryMath.IncrementBounded(warningCount);
                }

                i = i + 1;
                continue;
            }

            var sourceCompId = sourceRes.ComponentId!.Value;
            var sourceComp = FindComponent(baseline, sourceCompId);

            // Check C4ARCH004: Forbidden infrastructure namespace when allowExternalInfra is false.
            if (sourceComp.HasValue
                && !sourceComp.Value.Rules.AllowExternalInfra
                && SymbolResolver.IsForbiddenInfraNamespace(obs.TargetNamespace, forbiddenInfraPrefixes))
            {
                findings = findings.Add(new VerificationFinding(
                    ArchitectureDiagnosticId.C4ARCH004,
                    true,
                    sourceCompId,
                    null,
                    obs.TargetSymbol,
                    obs.FilePath,
                    obs.Line,
                    "Component '" + sourceCompId.Value + "' forbids external infrastructure but references '" + obs.TargetSymbol + "'."));
                errorCount = TelemetryMath.IncrementBounded(errorCount);
                i = i + 1;
                continue;
            }

            var targetRes = SymbolResolver.ResolveSymbol(
                baseline,
                obs.TargetAssembly,
                obs.TargetNamespace,
                obs.TargetMarkerAttribute);

            if (!targetRes.IsMapped)
            {
                if (SymbolResolver.IsArchitecturalAssembly(baseline, obs.TargetAssembly))
                {
                    findings = findings.Add(new VerificationFinding(
                        ArchitectureDiagnosticId.C4ARCH003,
                        false,
                        sourceCompId,
                        null,
                        obs.TargetSymbol,
                        obs.FilePath,
                        obs.Line,
                        "Referenced symbol '" + obs.TargetSymbol + "' in architectural assembly '" + obs.TargetAssembly + "' is unmapped."));
                    warningCount = TelemetryMath.IncrementBounded(warningCount);
                }

                i = i + 1;
                continue;
            }

            var targetCompId = targetRes.ComponentId!.Value;
            if (sourceCompId == targetCompId)
            {
                i = i + 1;
                continue;
            }

            var edge = FindRelationship(baseline.System.Relationships, sourceCompId, targetCompId);
            if (!edge.HasValue)
            {
                findings = findings.Add(new VerificationFinding(
                    ArchitectureDiagnosticId.C4ARCH001,
                    true,
                    sourceCompId,
                    targetCompId,
                    obs.TargetSymbol,
                    obs.FilePath,
                    obs.Line,
                    "Illegal cross-component dependency: '" + sourceCompId.Value + "' references '" + obs.TargetSymbol + "' in '" + targetCompId.Value + "'."));
                errorCount = TelemetryMath.IncrementBounded(errorCount);
                i = i + 1;
                continue;
            }

            // Check C4ARCH004: Target stereotype restriction.
            var targetComp = FindComponent(baseline, targetCompId);
            if (sourceComp.HasValue
                && targetComp.HasValue
                && sourceComp.Value.Rules.AllowedStereotypeTargets.Count > 0
                && !ContainsStereotype(sourceComp.Value.Rules.AllowedStereotypeTargets, targetComp.Value.Stereotype))
            {
                findings = findings.Add(new VerificationFinding(
                    ArchitectureDiagnosticId.C4ARCH004,
                    true,
                    sourceCompId,
                    targetCompId,
                    obs.TargetSymbol,
                    obs.FilePath,
                    obs.Line,
                    "Component '" + sourceCompId.Value + "' cannot target component '" + targetCompId.Value + "' due to stereotype rules."));
                errorCount = TelemetryMath.IncrementBounded(errorCount);
                i = i + 1;
                continue;
            }

            // Check C4ARCH002: Allowed symbol kind across a valid edge.
            if (edge.Value.AllowedSymbolKinds.Count > 0
                && !ContainsSymbolKind(edge.Value.AllowedSymbolKinds, obs.TargetSymbolKind))
            {
                findings = findings.Add(new VerificationFinding(
                    ArchitectureDiagnosticId.C4ARCH002,
                    true,
                    sourceCompId,
                    targetCompId,
                    obs.TargetSymbol,
                    obs.FilePath,
                    obs.Line,
                    "Illegal symbol kind across edge '" + sourceCompId.Value + "' -> '" + targetCompId.Value + "' for symbol '" + obs.TargetSymbol + "'."));
                errorCount = TelemetryMath.IncrementBounded(errorCount);
            }

            i = i + 1;
        }

        return new VerificationReport(
            errorCount.Value == 0,
            errorCount,
            warningCount,
            findings);
    }

    public static C4Component? FindComponent(C4Architecture architecture, ComponentId componentId)
    {
        var containers = architecture.System.Containers;
        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan index stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var comps = containers[cIdx].Components;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component scan index stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components shrink by one.");

                if (comps[kIdx].Id == componentId)
                {
                    return comps[kIdx];
                }

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        return null;
    }

    public static ContainerId? FindContainingContainer(C4Architecture architecture, ComponentId componentId)
    {
        var containers = architecture.System.Containers;
        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container scan index stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var comps = containers[cIdx].Components;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component scan index stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components shrink by one.");

                if (comps[kIdx].Id == componentId)
                {
                    return containers[cIdx].Id;
                }

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        return null;
    }

    public static C4Relationship? FindRelationship(
        ImmutableList<C4Relationship> relationships,
        ComponentId sourceId,
        ComponentId targetId)
    {
        var i = 0;
        while (i < relationships.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= relationships.Count, "Relationship scan index stays in bounds.");
            Spec.Decreases(relationships.Count - i, "Remaining relationships shrink by one.");

            var rel = relationships[i];
            if (rel.SourceId == sourceId && rel.TargetId == targetId)
            {
                return rel;
            }

            i = i + 1;
        }

        return null;
    }

    public static bool ContainsSymbolKind(
        ImmutableList<AllowedSymbolKind> allowed,
        AllowedSymbolKind kind)
    {
        var i = 0;
        while (i < allowed.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= allowed.Count, "AllowedSymbolKind scan stays in bounds.");
            Spec.Decreases(allowed.Count - i, "Remaining symbol kinds shrink by one.");

            if (allowed[i] == kind)
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    public static bool ContainsStereotype(
        ImmutableList<ComponentStereotype> allowed,
        ComponentStereotype stereotype)
    {
        var i = 0;
        while (i < allowed.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= allowed.Count, "Stereotype scan stays in bounds.");
            Spec.Decreases(allowed.Count - i, "Remaining stereotypes shrink by one.");

            if (allowed[i] == stereotype)
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }
}
