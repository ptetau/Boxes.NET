using System;
using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public readonly record struct SymbolResolutionResult(
    bool IsMapped,
    ComponentId? ComponentId,
    ContainerId? ContainerId,
    bool MatchedByMarkerAttribute,
    NonNegativeCount MatchedPrefixLength)
{
    [Invariant("A mapped symbol always carries both a ComponentId and a ContainerId; an unmapped symbol carries neither.")]
    public bool IsConsistent() =>
        IsMapped == (ComponentId.HasValue && ContainerId.HasValue);
}

public static class SymbolResolver
{
    public static ImmutableList<string> DefaultForbiddenInfraPrefixes() =>
        ImmutableList.Create(
            "Microsoft.EntityFrameworkCore",
            "System.Net.Http",
            "System.IO",
            "System.Data",
            "Microsoft.Data.SqlClient",
            "Npgsql",
            "Dapper",
            "StackExchange.Redis",
            "Azure.Storage",
            "Amazon.S3");

    /// <summary>
    /// Total function checking whether <paramref name="symbolNamespace"/> matches <paramref name="prefix"/>
    /// either by exact equality or as a dotted descendant namespace (e.g. "A.B.C" matches "A.B").
    /// </summary>
    public static bool NamespaceMatchesPrefix(string? symbolNamespace, string? prefix)
    {
        if (string.IsNullOrEmpty(symbolNamespace) || string.IsNullOrEmpty(prefix))
        {
            return false;
        }

        if (symbolNamespace.Length < prefix.Length)
        {
            return false;
        }

        if (symbolNamespace == prefix)
        {
            return true;
        }

        return symbolNamespace.StartsWith(prefix + ".", StringComparison.Ordinal);
    }

    /// <summary>
    /// Total function determining whether an external namespace belongs to a forbidden infrastructure prefix.
    /// </summary>
    public static bool IsForbiddenInfraNamespace(
        string? targetNamespace,
        ImmutableList<string> forbiddenPrefixes)
    {
        if (string.IsNullOrEmpty(targetNamespace))
        {
            return false;
        }

        var i = 0;
        while (i < forbiddenPrefixes.Count)
        {
            Spec.LoopInvariant(
                i >= 0 && i <= forbiddenPrefixes.Count,
                "Prefix scan index stays within bounds of the forbidden infrastructure list.");
            Spec.Decreases(forbiddenPrefixes.Count - i, "Remaining prefixes shrink by one per step.");

            var prefix = forbiddenPrefixes[i];
            if (NamespaceMatchesPrefix(targetNamespace, prefix))
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    /// <summary>
    /// Resolves a .NET symbol to at most one C4 ComponentId using strict Specification Section 2.2 precedence:
    /// 1. Explicit [Component("...")] marker attribute on the type or assembly.
    /// 2. Longest-prefix match against mapping.rootNamespaces within mapping.assemblyName.
    /// 3. Unmapped (raises C4ERR001 / C4ARCH003 for symbols inside architectural assemblies).
    /// </summary>
    public static SymbolResolutionResult ResolveSymbol(
        C4Architecture architecture,
        string? assemblyName,
        string? symbolNamespace,
        string? explicitComponentMarker)
    {
        Spec.Ensures<SymbolResolutionResult>(
            result => !result.MatchedByMarkerAttribute || result.IsMapped,
            "Any marker attribute hit produces a mapped component result.");

        // Precedence 1: Explicit [Component("...")] marker attribute.
        if (!string.IsNullOrWhiteSpace(explicitComponentMarker))
        {
            var markerMatch = FindByMarker(architecture.System.Containers, explicitComponentMarker);
            if (markerMatch.IsMapped)
            {
                return markerMatch;
            }
        }

        // Precedence 2: Longest-prefix match against mapping.rootNamespaces within mapping.assemblyName.
        return FindByLongestNamespacePrefix(
            architecture.System.Containers,
            assemblyName,
            symbolNamespace);
    }

    /// <summary>
    /// Checks whether an assembly belongs to any container declared in the C4 architecture.
    /// </summary>
    public static bool IsArchitecturalAssembly(C4Architecture architecture, string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        var containers = architecture.System.Containers;
        var i = 0;
        while (i < containers.Count)
        {
            Spec.LoopInvariant(
                i >= 0 && i <= containers.Count,
                "Container scan index remains in range.");
            Spec.Decreases(containers.Count - i, "Remaining containers shrink by one per step.");

            if (containers[i].Mapping.AssemblyName.Value == assemblyName)
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    private static SymbolResolutionResult FindByMarker(
        ImmutableList<C4Container> containers,
        string explicitMarker)
    {
        Spec.Ensures<SymbolResolutionResult>(
            result => !result.MatchedByMarkerAttribute || result.IsMapped,
            "Marker matches always return a mapped component.");

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container index stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers decrease by 1.");

            var container = containers[cIdx];
            var comps = container.Components;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component index stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components decrease by 1.");

                var comp = comps[kIdx];
                if (comp.Id.Value == explicitMarker
                    || (comp.Mapping.MarkerAttribute != null && comp.Mapping.MarkerAttribute == explicitMarker))
                {
                    return new SymbolResolutionResult(
                        true,
                        comp.Id,
                        container.Id,
                        true,
                        NonNegativeCount.From(0));
                }

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        return new SymbolResolutionResult(false, null, null, false, NonNegativeCount.From(0));
    }

    private static SymbolResolutionResult FindByLongestNamespacePrefix(
        ImmutableList<C4Container> containers,
        string? assemblyName,
        string? symbolNamespace)
    {
        Spec.Ensures<SymbolResolutionResult>(
            result => !result.MatchedByMarkerAttribute,
            "Namespace prefix resolution never reports a marker attribute match.");

        if (string.IsNullOrEmpty(assemblyName) || string.IsNullOrEmpty(symbolNamespace))
        {
            return new SymbolResolutionResult(false, null, null, false, NonNegativeCount.From(0));
        }

        bool found = false;
        ComponentId? bestComponent = null;
        ContainerId? bestContainer = null;
        int bestLen = -1;

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(
                cIdx >= 0 && cIdx <= containers.Count
                && found == (bestComponent.HasValue && bestContainer.HasValue)
                && bestLen <= 512,
                "Longest-prefix scan keeps matched state and best prefix length consistent.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers decrease by 1.");

            var container = containers[cIdx];
            if (container.Mapping.AssemblyName.Value == assemblyName)
            {
                var comps = container.Components;
                var kIdx = 0;
                while (kIdx < comps.Count)
                {
                    Spec.LoopInvariant(
                        kIdx >= 0 && kIdx <= comps.Count
                        && found == (bestComponent.HasValue && bestContainer.HasValue)
                        && bestLen <= 512,
                        "Component scan keeps matched state consistent.");
                    Spec.Decreases(comps.Count - kIdx, "Remaining components decrease by 1.");

                    var comp = comps[kIdx];
                    var prefixes = comp.Mapping.RootNamespaces;
                    var pIdx = 0;
                    while (pIdx < prefixes.Count)
                    {
                        Spec.LoopInvariant(
                            pIdx >= 0 && pIdx <= prefixes.Count
                            && found == (bestComponent.HasValue && bestContainer.HasValue)
                            && bestLen <= 512,
                            "Prefix scan preserves longest-match invariant.");
                        Spec.Decreases(prefixes.Count - pIdx, "Remaining prefixes decrease by 1.");

                        var prefix = prefixes[pIdx].Value;
                        if (NamespaceMatchesPrefix(symbolNamespace, prefix) && prefix.Length > bestLen)
                        {
                            found = true;
                            bestComponent = comp.Id;
                            bestContainer = container.Id;
                            bestLen = prefix.Length;
                        }

                        pIdx = pIdx + 1;
                    }

                    kIdx = kIdx + 1;
                }
            }

            cIdx = cIdx + 1;
        }

        if (!found || !bestComponent.HasValue || !bestContainer.HasValue || bestLen < 0)
        {
            return new SymbolResolutionResult(false, null, null, false, NonNegativeCount.From(0));
        }

        return new SymbolResolutionResult(
            true,
            bestComponent,
            bestContainer,
            false,
            NonNegativeCount.From(bestLen));
    }
}
