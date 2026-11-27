using System;
using System.Collections.Immutable;
using System.Linq;

namespace Boxes.Analyzer;

internal sealed class AnalyzerComponentRule
{
    public AnalyzerComponentRule(
        string componentId,
        string containerId,
        string assemblyName,
        ImmutableArray<string> rootNamespaces,
        string? markerAttribute,
        string stereotype,
        bool allowExternalInfra,
        ImmutableHashSet<string> allowedStereotypeTargets)
    {
        ComponentId = componentId;
        ContainerId = containerId;
        AssemblyName = assemblyName;
        RootNamespaces = rootNamespaces;
        MarkerAttribute = markerAttribute;
        Stereotype = stereotype;
        AllowExternalInfra = allowExternalInfra;
        AllowedStereotypeTargets = allowedStereotypeTargets;
    }

    public string ComponentId { get; }
    public string ContainerId { get; }
    public string AssemblyName { get; }
    public ImmutableArray<string> RootNamespaces { get; }
    public string? MarkerAttribute { get; }
    public string Stereotype { get; }
    public bool AllowExternalInfra { get; }
    public ImmutableHashSet<string> AllowedStereotypeTargets { get; }
}

internal sealed class AnalyzerEdgeRule
{
    public AnalyzerEdgeRule(string sourceId, string targetId, ImmutableHashSet<string> allowedSymbolKinds)
    {
        SourceId = sourceId;
        TargetId = targetId;
        AllowedSymbolKinds = allowedSymbolKinds;
    }

    public string SourceId { get; }
    public string TargetId { get; }
    public ImmutableHashSet<string> AllowedSymbolKinds { get; }
}

internal sealed class CompiledRulesetIndex
{
    public CompiledRulesetIndex(
        ImmutableDictionary<string, AnalyzerComponentRule> componentsById,
        ImmutableDictionary<string, ImmutableArray<AnalyzerComponentRule>> componentsByAssembly,
        ImmutableDictionary<string, AnalyzerComponentRule> componentsByMarker,
        ImmutableDictionary<string, AnalyzerEdgeRule> allowedEdgesByKey,
        ImmutableArray<string> forbiddenInfraPrefixes)
    {
        ComponentsById = componentsById;
        ComponentsByAssembly = componentsByAssembly;
        ComponentsByMarker = componentsByMarker;
        AllowedEdgesByKey = allowedEdgesByKey;
        ForbiddenInfraPrefixes = forbiddenInfraPrefixes;
    }

    public ImmutableDictionary<string, AnalyzerComponentRule> ComponentsById { get; }
    public ImmutableDictionary<string, ImmutableArray<AnalyzerComponentRule>> ComponentsByAssembly { get; }
    public ImmutableDictionary<string, AnalyzerComponentRule> ComponentsByMarker { get; }
    public ImmutableDictionary<string, AnalyzerEdgeRule> AllowedEdgesByKey { get; }
    public ImmutableArray<string> ForbiddenInfraPrefixes { get; }

    public bool IsArchitecturalAssembly(string assemblyName) =>
        ComponentsByAssembly.ContainsKey(assemblyName);

    public AnalyzerComponentRule? Resolve(string assemblyName, string symbolNamespace, string? explicitMarker)
    {
        // Precedence 1: Explicit [Component("...")] marker attribute.
        if (!string.IsNullOrWhiteSpace(explicitMarker))
        {
            if (ComponentsById.TryGetValue(explicitMarker!, out var byId))
            {
                return byId;
            }

            if (ComponentsByMarker.TryGetValue(explicitMarker!, out var byMarker))
            {
                return byMarker;
            }
        }

        // Precedence 2: Longest-prefix match against rootNamespaces within assemblyName.
        if (!ComponentsByAssembly.TryGetValue(assemblyName, out var candidates))
        {
            return null;
        }

        AnalyzerComponentRule? best = null;
        int bestLen = -1;
        foreach (var candidate in candidates)
        {
            foreach (var prefix in candidate.RootNamespaces)
            {
                if (NamespaceMatchesPrefix(symbolNamespace, prefix) && prefix.Length > bestLen)
                {
                    best = candidate;
                    bestLen = prefix.Length;
                }
            }
        }

        return best;
    }

    public bool TryGetAllowedEdge(string sourceId, string targetId, out AnalyzerEdgeRule? edge) =>
        AllowedEdgesByKey.TryGetValue(MakeEdgeKey(sourceId, targetId), out edge);

    public bool IsForbiddenInfraNamespace(string targetNamespace)
    {
        foreach (var prefix in ForbiddenInfraPrefixes)
        {
            if (NamespaceMatchesPrefix(targetNamespace, prefix))
            {
                return true;
            }
        }

        return false;
    }

    public static string MakeEdgeKey(string sourceId, string targetId) => sourceId + "->" + targetId;

    public static bool NamespaceMatchesPrefix(string symbolNamespace, string prefix)
    {
        if (string.IsNullOrEmpty(prefix) || symbolNamespace.Length < prefix.Length)
        {
            return false;
        }

        if (string.Equals(symbolNamespace, prefix, StringComparison.Ordinal))
        {
            return true;
        }

        return symbolNamespace.Length > prefix.Length
            && symbolNamespace.StartsWith(prefix, StringComparison.Ordinal)
            && symbolNamespace[prefix.Length] == '.';
    }
}

internal static class RulesetLoader
{
    public static CompiledRulesetIndex? TryLoad(string json)
    {
        if (MinimalJson.TryParse(json) is not JsonValue.Obj root)
        {
            return null;
        }

        var compById = ImmutableDictionary.CreateBuilder<string, AnalyzerComponentRule>(StringComparer.Ordinal);
        var compByMarker = ImmutableDictionary.CreateBuilder<string, AnalyzerComponentRule>(StringComparer.Ordinal);
        var compList = ImmutableArray.CreateBuilder<AnalyzerComponentRule>();

        foreach (var node in root.GetArray("components"))
        {
            if (node is not JsonValue.Obj obj)
            {
                continue;
            }

            var id = obj.GetString("componentId") ?? obj.GetString("id");
            var asm = obj.GetString("assemblyName");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(asm))
            {
                continue;
            }

            var rule = new AnalyzerComponentRule(
                componentId: id!,
                containerId: obj.GetString("containerId") ?? string.Empty,
                assemblyName: asm!,
                rootNamespaces: obj.GetStringArray("rootNamespaces"),
                markerAttribute: obj.GetString("markerAttribute"),
                stereotype: obj.GetString("stereotype") ?? "Custom",
                allowExternalInfra: obj.GetBool("allowExternalInfra") ?? true,
                allowedStereotypeTargets: obj.GetStringArray("allowedStereotypeTargets").ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));

            compById[rule.ComponentId] = rule;
            if (!string.IsNullOrWhiteSpace(rule.MarkerAttribute))
            {
                compByMarker[rule.MarkerAttribute!] = rule;
            }

            compList.Add(rule);
        }

        var compByAsm = compList
            .GroupBy(c => c.AssemblyName, StringComparer.Ordinal)
            .ToImmutableDictionary(
                g => g.Key,
                g => g.ToImmutableArray(),
                StringComparer.Ordinal);

        var edgesByKey = ImmutableDictionary.CreateBuilder<string, AnalyzerEdgeRule>(StringComparer.Ordinal);
        foreach (var node in root.GetArray("allowedEdges"))
        {
            if (node is not JsonValue.Obj obj)
            {
                continue;
            }

            var src = obj.GetString("sourceId");
            var tgt = obj.GetString("targetId");
            if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(tgt))
            {
                continue;
            }

            var kinds = obj.GetStringArray("allowedSymbolKinds").ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
            edgesByKey[CompiledRulesetIndex.MakeEdgeKey(src!, tgt!)] = new AnalyzerEdgeRule(src!, tgt!, kinds);
        }

        var forbiddenInfra = root.GetStringArray("forbiddenInfraPrefixes");

        return new CompiledRulesetIndex(
            compById.ToImmutable(),
            compByAsm,
            compByMarker.ToImmutable(),
            edgesByKey.ToImmutable(),
            forbiddenInfra);
    }
}
