using System;
using System.Collections.Immutable;
using System.Linq;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public readonly record struct DiagnosticHelpEntry(
    ArchitectureDiagnosticId Id,
    string BannerTitle,
    string Severity,
    string WhyItExists,
    string FixGuidance,
    string ExampleFixCommand);

public readonly record struct WorkflowGuidance(
    string Phase,
    string Summary,
    string RecommendedCommand,
    bool IsBlocked);

public readonly record struct CyclePair(
    ComponentId First,
    ComponentId Second);

/// <summary>
/// Pure functional, Z3-verified Agent-UX engine powering:
/// - Elm-style diagnostic explanations & concrete fix hints (C4ERR001, C4ARCH001-C4ARCH004)
/// - Deterministic next-step workflow guidance (c4 status)
/// - Token-efficient architecture graph queries (c4 query)
/// - Damerau-Levenshtein "Did you mean ...?" typo recovery for component/container IDs
/// </summary>
public static class AgentUxEngine
{
    /// <summary>
    /// Returns structured plain-English rationale, banner title, and actionable fix guidance
    /// for every Boxes.NET architectural diagnostic code.
    /// </summary>
    public static DiagnosticHelpEntry GetDiagnosticHelp(ArchitectureDiagnosticId id)
    {
        return id switch
        {
            ArchitectureDiagnosticId.C4ERR001 => new DiagnosticHelpEntry(
                ArchitectureDiagnosticId.C4ERR001,
                "UNMAPPED ARCHITECTURAL SYMBOL",
                "Warning",
                "Every type inside an architectural assembly must belong to a declared C4 component so hidden coupling cannot slip past boundary analysis.",
                "Move the type under a declared component rootNamespace, annotate it with [Component(\"cmp-id\")], or register a new component.",
                "c4 mutate --in architecture.c4.json --out architecture.c4.json --op \"add-component <containerId> <compId> <Name> DomainCore <RootNs>\""),

            ArchitectureDiagnosticId.C4ARCH001 => new DiagnosticHelpEntry(
                ArchitectureDiagnosticId.C4ARCH001,
                "ILLEGAL CROSS-COMPONENT DEPENDENCY",
                "Error",
                "Undeclared dependencies erode modular boundaries and create accidental coupling or cycles across C4 components.",
                "Remove the direct reference, pass data via a SharedContract/Domain Event, invert via a Port interface, or explicitly approve the edge in C4-IR.",
                "c4 query --sln <App.sln> --call-sites <sourceId> <targetId>"),

            ArchitectureDiagnosticId.C4ARCH002 => new DiagnosticHelpEntry(
                ArchitectureDiagnosticId.C4ARCH002,
                "ILLEGAL SYMBOL KIND ACROSS EDGE",
                "Error",
                "Edges restricted to contract symbol kinds (Interface, Record, Enum) prevent leaking concrete implementation classes across boundaries.",
                "Depend on an Interface, Record, or Enum contract in the target component instead of instantiating or referencing a concrete Class.",
                "c4 query --sln <App.sln> --dependencies-of <sourceId>"),

            ArchitectureDiagnosticId.C4ARCH003 => new DiagnosticHelpEntry(
                ArchitectureDiagnosticId.C4ARCH003,
                "UNMAPPED ARCHITECTURAL SYMBOL",
                "Warning",
                "An unmapped type inside a tracked assembly bypasses compile-time C4ARCH001/C4ARCH004 checks.",
                "Move the type into a component rootNamespace or tag it with [Component(\"cmp-id\")].",
                "c4 doctor --sln <App.sln>"),

            ArchitectureDiagnosticId.C4ARCH004 => new DiagnosticHelpEntry(
                ArchitectureDiagnosticId.C4ARCH004,
                "FORBIDDEN INFRASTRUCTURE DEPENDENCY",
                "Error",
                "Components with allowExternalInfra=false (such as DomainCore) must stay pure and deterministic—free from file I/O, HTTP, SQL, or disallowed stereotypes.",
                "Define a narrow Port interface in the pure component and implement it inside an InfrastructureAdapter component (invert-dep).",
                "c4 mutate --in architecture.c4.json --out architecture.v2.json --op \"invert-dep <domainId> <infraId> rel-port\""),

            _ => new DiagnosticHelpEntry(
                id,
                "ARCHITECTURAL RULE VIOLATION",
                "Error",
                "Code violates canonical architecture.c4.json rules.",
                "Inspect findings with `c4 verify --format json` and align code or update architecture.c4.json.",
                "c4 verify --sln <App.sln> --format json")
        };
    }

    /// <summary>
    /// Computes deterministic next-step guidance for LLM agents inspecting repository state (`c4 status`).
    /// Formally proves that PendingResolution always marks IsBlocked=true and ReadyToExecute is never blocked.
    /// </summary>
    public static WorkflowGuidance RecommendNextStep(
        bool hasBaseline,
        bool hasRuleset,
        bool hasPlan,
        MigrationPlanStatus planStatus,
        NonNegativeCount unresolvedObligations,
        NonNegativeCount verificationErrors,
        NonNegativeCount smellCount)
    {
        Spec.Ensures<WorkflowGuidance>(
            result => !hasPlan || planStatus != MigrationPlanStatus.PendingResolution || result.IsBlocked,
            "When an active migration plan is in PendingResolution, workflow guidance must report IsBlocked=true.");
        Spec.Ensures<WorkflowGuidance>(
            result => !hasPlan || planStatus != MigrationPlanStatus.ReadyToExecute || unresolvedObligations.Value != 0 || !result.IsBlocked,
            "A ReadyToExecute plan with zero unresolved obligations is never blocked.");

        if (hasPlan && planStatus == MigrationPlanStatus.PendingResolution)
        {
            return new WorkflowGuidance(
                "PlanResolution",
                "MigrationPlan is blocked in PendingResolution; compile ResolutionPromptPackages for every open obligation.",
                "c4 resolve --plan .c4engine/migration-plan.json --obligation obl-001 --pattern PortAndAdapter --prompt \"<instructions>\"",
                true);
        }

        if (hasPlan && planStatus == MigrationPlanStatus.ReadyToExecute && unresolvedObligations.Value == 0)
        {
            return new WorkflowGuidance(
                "ReadyToApply",
                "All migration obligations are compiled and locked; ready to execute deterministic + scoped passes.",
                "c4 apply --plan .c4engine/migration-plan.json --sln <App.sln>",
                false);
        }

        if (!hasBaseline)
        {
            return new WorkflowGuidance(
                "Onboarding",
                "No canonical architecture.c4.json baseline exists yet.",
                "c4 init --sln <App.sln> --harden",
                false);
        }

        if (verificationErrors.Value > 0)
        {
            return new WorkflowGuidance(
                "DriftDetected",
                "Codebase violates architecture.c4.json; inspect findings or generate a gated migration plan.",
                "c4 verify --sln <App.sln> --format elm",
                true);
        }

        if (!hasRuleset)
        {
            return new WorkflowGuidance(
                "HardenGuardrails",
                "Baseline exists but compiled architecture.rules.json is missing for compile-time Roslyn enforcement.",
                "c4 init --sln <App.sln> --harden",
                false);
        }

        if (smellCount.Value > 0)
        {
            return new WorkflowGuidance(
                "CoDesign",
                "Codebase conforms to baseline but architectural smells remain; reshape target C4_v2 via c4 mutate.",
                "c4 query --sln <App.sln> --smells --format json",
                false);
        }

        return new WorkflowGuidance(
            "Verified",
            "Codebase conforms to architecture.c4.json with zero smells and compile-time guardrails active.",
            "c4 doctor --sln <App.sln> --format json",
            false);
    }

    /// <summary>
    /// Returns all outgoing relationships starting at <paramref name="componentId"/>.
    /// </summary>
    public static ImmutableList<C4Relationship> FindDependenciesOf(
        C4Architecture architecture,
        ComponentId componentId)
    {
        var result = ImmutableList<C4Relationship>.Empty;
        var rels = architecture.System.Relationships;
        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Outgoing dependency scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining relationships shrink by one.");

            if (rels[i].SourceId == componentId)
            {
                result = result.Add(rels[i]);
            }

            i = i + 1;
        }

        return result;
    }

    /// <summary>
    /// Returns all incoming relationships targeting <paramref name="componentId"/>.
    /// </summary>
    public static ImmutableList<C4Relationship> FindDependentsOf(
        C4Architecture architecture,
        ComponentId componentId)
    {
        var result = ImmutableList<C4Relationship>.Empty;
        var rels = architecture.System.Relationships;
        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Incoming dependent scan stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining relationships shrink by one.");

            if (rels[i].TargetId == componentId)
            {
                result = result.Add(rels[i]);
            }

            i = i + 1;
        }

        return result;
    }

    /// <summary>
    /// Finds all bidirectional cycles (A &lt;-&gt; B) present in the architecture.
    /// </summary>
    public static ImmutableList<CyclePair> FindBidirectionalCycles(C4Architecture architecture)
    {
        var cycles = ImmutableList<CyclePair>.Empty;
        var rels = architecture.System.Relationships;
        var i = 0;
        while (i < rels.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= rels.Count, "Cycle scan index stays in bounds.");
            Spec.Decreases(rels.Count - i, "Remaining relationships shrink by one.");

            var rel = rels[i];
            if (ConformanceVerifier.FindRelationship(rels, rel.TargetId, rel.SourceId).HasValue)
            {
                if (!ContainsCyclePair(cycles, rel.SourceId, rel.TargetId))
                {
                    cycles = cycles.Add(new CyclePair(rel.SourceId, rel.TargetId));
                }
            }

            i = i + 1;
        }

        return cycles;
    }

    private static bool ContainsCyclePair(
        ImmutableList<CyclePair> cycles,
        ComponentId a,
        ComponentId b)
    {
        var i = 0;
        while (i < cycles.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= cycles.Count, "Cycle deduplication index stays in bounds.");
            Spec.Decreases(cycles.Count - i, "Remaining pairs shrink by one.");

            var p = cycles[i];
            if ((p.First == a && p.Second == b) || (p.First == b && p.Second == a))
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    /// <summary>
    /// Suggests the closest valid component/container ID using Damerau-Levenshtein edit distance
    /// so agents recover immediately from typos ("Did you mean 'cmp-invoicing'?").
    /// </summary>
    [Unverifiable]
    public static string? SuggestClosestId(string unknownId, ImmutableList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(unknownId) || candidates.Count == 0)
        {
            return null;
        }

        string? best = null;
        int bestDist = int.MaxValue;
        var needle = unknownId.Trim().ToLowerInvariant();

        foreach (var cand in candidates)
        {
            var hay = cand.ToLowerInvariant();
            if (hay.Contains(needle, StringComparison.Ordinal) || needle.Contains(hay, StringComparison.Ordinal))
            {
                var d = Math.Abs(hay.Length - needle.Length);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = cand;
                }

                continue;
            }

            int dist = DamerauLevenshtein(needle, hay);
            int maxAllowed = Math.Max(3, hay.Length / 2);
            if (dist <= maxAllowed && dist < bestDist)
            {
                bestDist = dist;
                best = cand;
            }
        }

        return best;
    }

    [Unverifiable]
    public static ImmutableList<string> CollectAllComponentIds(C4Architecture architecture) =>
        architecture.System.Containers
            .SelectMany(c => c.Components)
            .Select(c => c.Id.Value)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToImmutableList();

    [Unverifiable]
    public static ImmutableList<string> CollectAllContainerIds(C4Architecture architecture) =>
        architecture.System.Containers
            .Select(c => c.Id.Value)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToImmutableList();

    [Unverifiable]
    private static int DamerauLevenshtein(string s, string t)
    {
        int n = s.Length;
        int m = t.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                int del = d[i - 1, j] + 1;
                int ins = d[i, j - 1] + 1;
                int sub = d[i - 1, j - 1] + cost;
                int min = Math.Min(Math.Min(del, ins), sub);
                if (i > 1 && j > 1 && s[i - 1] == t[j - 2] && s[i - 2] == t[j - 1])
                {
                    min = Math.Min(min, d[i - 2, j - 2] + cost);
                }

                d[i, j] = min;
            }
        }

        return d[n, m];
    }
}
