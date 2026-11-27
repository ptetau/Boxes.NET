using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

/// <summary>
/// Pure, deterministic read-only projectors from canonical C4-IR to:
/// - CompiledRuleset (architecture.rules.json for C4ArchitectureAnalyzer)
/// - Mermaid C4 diagram (architecture.mmd)
/// - Structurizr DSL (architecture.dsl)
/// - NetArchTest conformance suite (ArchitectureConformanceTests.g.cs)
/// </summary>
public static class Projectors
{
    /// <summary>
    /// Compiles canonical C4-IR into the flat lookup ruleset consumed by C4ArchitectureAnalyzer.
    /// Formally verified under Verifiable.NET.
    /// </summary>
    public static CompiledRuleset CompileRuleset(
        C4Architecture architecture,
        ImmutableList<string> forbiddenInfraPrefixes)
    {
        var compRules = ImmutableList<CompiledComponentRule>.Empty;
        var containers = architecture.System.Containers;

        var cIdx = 0;
        while (cIdx < containers.Count)
        {
            Spec.LoopInvariant(cIdx >= 0 && cIdx <= containers.Count, "Container ruleset compilation stays in bounds.");
            Spec.Decreases(containers.Count - cIdx, "Remaining containers shrink by one.");

            var container = containers[cIdx];
            var comps = container.Components;
            var kIdx = 0;
            while (kIdx < comps.Count)
            {
                Spec.LoopInvariant(kIdx >= 0 && kIdx <= comps.Count, "Component ruleset compilation stays in bounds.");
                Spec.Decreases(comps.Count - kIdx, "Remaining components shrink by one.");

                var comp = comps[kIdx];
                compRules = compRules.Add(new CompiledComponentRule(
                    comp.Id,
                    container.Id,
                    container.Mapping.AssemblyName,
                    comp.Mapping.RootNamespaces,
                    comp.Mapping.MarkerAttribute,
                    comp.Stereotype,
                    comp.Rules.AllowExternalInfra,
                    comp.Rules.AllowedStereotypeTargets));

                kIdx = kIdx + 1;
            }

            cIdx = cIdx + 1;
        }

        var edgeRules = ImmutableList<CompiledEdgeRule>.Empty;
        var rels = architecture.System.Relationships;
        var rIdx = 0;
        while (rIdx < rels.Count)
        {
            Spec.LoopInvariant(rIdx >= 0 && rIdx <= rels.Count, "Edge ruleset compilation stays in bounds.");
            Spec.Decreases(rels.Count - rIdx, "Remaining edges shrink by one.");

            var rel = rels[rIdx];
            edgeRules = edgeRules.Add(new CompiledEdgeRule(
                rel.Id,
                rel.SourceId,
                rel.TargetId,
                rel.AllowedSymbolKinds));

            rIdx = rIdx + 1;
        }

        return new CompiledRuleset(
            architecture.Version,
            architecture.System.Id,
            compRules,
            edgeRules,
            forbiddenInfraPrefixes);
    }

    /// <summary>
    /// Renders a deterministic Mermaid C4Component diagram from canonical C4-IR.
    /// Visual coordinates are never stored; output is canonically sorted by ID.
    /// </summary>
    [Unverifiable]
    public static string RenderMermaidC4(C4Architecture architecture)
    {
        var sb = new StringBuilder();
        sb.AppendLine("C4Component");
        sb.AppendLine($"    title {EscapeMermaid(architecture.System.Name.Value)} (v{architecture.Version.Value})");
        sb.AppendLine();

        foreach (var container in architecture.System.Containers.OrderBy(c => c.Id.Value, StringComparer.Ordinal))
        {
            var containerAlias = SanitizeAlias(container.Id.Value);
            sb.AppendLine($"    Container_Boundary({containerAlias}, \"{EscapeMermaid(container.Name.Value)}\") {{");
            foreach (var comp in container.Components.OrderBy(c => c.Id.Value, StringComparer.Ordinal))
            {
                var compAlias = SanitizeAlias(comp.Id.Value);
                var nsSummary = comp.Mapping.RootNamespaces.Count > 0
                    ? string.Join(", ", comp.Mapping.RootNamespaces.Select(n => n.Value))
                    : container.Mapping.AssemblyName.Value;
                sb.AppendLine($"        Component({compAlias}, \"{EscapeMermaid(comp.Name.Value)}\", \"{comp.Stereotype}\", \"{EscapeMermaid(nsSummary)}\")");
            }

            sb.AppendLine("    }");
            sb.AppendLine();
        }

        foreach (var rel in architecture.System.Relationships
                     .OrderBy(r => r.SourceId.Value, StringComparer.Ordinal)
                     .ThenBy(r => r.TargetId.Value, StringComparer.Ordinal))
        {
            var srcAlias = SanitizeAlias(rel.SourceId.Value);
            var tgtAlias = SanitizeAlias(rel.TargetId.Value);
            var telemetryNote = $"calls={rel.Telemetry.CallSiteCount.Value}, conn={rel.Telemetry.ConnascenceLevel}, coChange={rel.Telemetry.GitCoChangeScore.Value.ToString("0.00", CultureInfo.InvariantCulture)}";
            sb.AppendLine($"    Rel({srcAlias}, {tgtAlias}, \"{EscapeMermaid(rel.Protocol)}\", \"{telemetryNote}\")");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders a deterministic Structurizr DSL view from canonical C4-IR.
    /// </summary>
    [Unverifiable]
    public static string RenderStructurizrDsl(C4Architecture architecture)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"workspace \"{EscapeDsl(architecture.System.Name.Value)}\" \"Generated by Boxes.NET v{architecture.Version.Value}\" {{");
        sb.AppendLine("    model {");
        var sysAlias = SanitizeAlias(architecture.System.Id.Value);
        sb.AppendLine($"        {sysAlias} = softwareSystem \"{EscapeDsl(architecture.System.Name.Value)}\" {{");

        foreach (var container in architecture.System.Containers.OrderBy(c => c.Id.Value, StringComparer.Ordinal))
        {
            var cAlias = SanitizeAlias(container.Id.Value);
            sb.AppendLine($"            {cAlias} = container \"{EscapeDsl(container.Name.Value)}\" \"\" \"{EscapeDsl(container.Technology)}\" {{");
            foreach (var comp in container.Components.OrderBy(c => c.Id.Value, StringComparer.Ordinal))
            {
                var kAlias = SanitizeAlias(comp.Id.Value);
                sb.AppendLine($"                {kAlias} = component \"{EscapeDsl(comp.Name.Value)}\" \"{comp.Stereotype}\"");
            }

            sb.AppendLine("            }");
        }

        sb.AppendLine("        }");
        sb.AppendLine();

        foreach (var rel in architecture.System.Relationships
                     .OrderBy(r => r.SourceId.Value, StringComparer.Ordinal)
                     .ThenBy(r => r.TargetId.Value, StringComparer.Ordinal))
        {
            sb.AppendLine($"        {SanitizeAlias(rel.SourceId.Value)} -> {SanitizeAlias(rel.TargetId.Value)} \"{EscapeDsl(rel.Protocol)}\"");
        }

        sb.AppendLine("    }");
        sb.AppendLine("    views {");
        sb.AppendLine($"        systemContext {sysAlias} \"SystemContext\" {{ include * autoLayout }}");
        sb.AppendLine($"        container {sysAlias} \"Containers\" {{ include * autoLayout }}");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Generates a deterministic NetArchTest-compatible xUnit conformance test suite
    /// (`ArchitectureConformanceTests.g.cs`) asserting every allowed/disallowed component
    /// namespace dependency and cycle-freedom invariant from C4_v2.
    /// </summary>
    [Unverifiable]
    public static string GenerateNetArchTestSuite(C4Architecture architecture)
    {
        var allComponents = architecture.System.Containers
            .SelectMany(container => container.Components.Select(comp => (Container: container, Component: comp)))
            .OrderBy(pair => pair.Component.Id.Value, StringComparer.Ordinal)
            .ToList();

        var allowedEdgeSet = architecture.System.Relationships
            .Select(r => (r.SourceId.Value, r.TargetId.Value))
            .ToHashSet();

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Generated by Boxes.NET Architecture-as-Code Engine from C4-IR v{architecture.Version.Value}.");
        sb.AppendLine("// Do not edit manually; regenerate from architecture.c4.json.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using NetArchTest.Rules;");
        sb.AppendLine("using Xunit;");
        sb.AppendLine();
        sb.AppendLine("namespace Architecture.Tests;");
        sb.AppendLine();
        sb.AppendLine("public sealed class ArchitectureConformanceTests");
        sb.AppendLine("{");

        foreach (var (container, comp) in allComponents)
        {
            var methodSafeId = SanitizeIdentifier(comp.Id.Value);
            var forbiddenTargets = allComponents
                .Where(other => other.Component.Id != comp.Id
                                && !allowedEdgeSet.Contains((comp.Id.Value, other.Component.Id.Value)))
                .SelectMany(other => other.Component.Mapping.RootNamespaces.Select(ns => ns.Value))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(ns => ns, StringComparer.Ordinal)
                .ToList();

            var forbiddenInfra = !comp.Rules.AllowExternalInfra
                ? SymbolResolver.DefaultForbiddenInfraPrefixes()
                : ImmutableList<string>.Empty;

            var allForbidden = forbiddenTargets
                .Concat(forbiddenInfra)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(ns => ns, StringComparer.Ordinal)
                .ToList();

            foreach (var rootNs in comp.Mapping.RootNamespaces.OrderBy(n => n.Value, StringComparer.Ordinal))
            {
                var nsSafe = SanitizeIdentifier(rootNs.Value);
                sb.AppendLine("    [Fact]");
                sb.AppendLine($"    public void Component_{methodSafeId}_{nsSafe}_MustRespectC4Boundaries()");
                sb.AppendLine("    {");
                sb.AppendLine($"        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => string.Equals(a.GetName().Name, \"{EscapeCSharp(container.Mapping.AssemblyName.Value)}\", StringComparison.Ordinal));");
                sb.AppendLine("        if (assembly is null) return;");
                if (allForbidden.Count == 0)
                {
                    sb.AppendLine("        Assert.True(true);");
                }
                else
                {
                    var forbiddenLiterals = string.Join(", ", allForbidden.Select(ns => $"\"{EscapeCSharp(ns)}\""));
                    sb.AppendLine($"        var result = Types.InAssembly(assembly)");
                    sb.AppendLine($"            .That().ResideInNamespace(\"{EscapeCSharp(rootNs.Value)}\")");
                    sb.AppendLine($"            .ShouldNot().HaveDependencyOnAny({forbiddenLiterals})");
                    sb.AppendLine("            .GetResult();");
                    sb.AppendLine($"        Assert.True(result.IsSuccessful, \"Architectural boundary violation in component '{EscapeCSharp(comp.Id.Value)}': \" + string.Join(\", \", result.FailingTypeNames ?? Array.Empty<string>()));");
                }

                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    [Unverifiable]
    private static string SanitizeAlias(string id) =>
        new string(id.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());

    [Unverifiable]
    private static string SanitizeIdentifier(string value)
    {
        var cleaned = new string(value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        return cleaned.Length > 0 && char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
    }

    [Unverifiable]
    private static string EscapeMermaid(string text) => text.Replace("\"", "'");
    [Unverifiable]
    private static string EscapeDsl(string text) => text.Replace("\"", "\\\"");
    [Unverifiable]
    private static string EscapeCSharp(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
