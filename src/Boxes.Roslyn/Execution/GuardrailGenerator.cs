using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Serialization;

namespace Boxes.Roslyn.Execution;

public sealed record GeneratedGuardrailPaths(
    string ArchitectureJsonPath,
    string RulesJsonPath,
    string MermaidPath,
    string StructurizrDslPath,
    string NetArchTestPath);

/// <summary>
/// Stage C — Guardrail Compilation:
/// Emits canonical architecture.c4.json, architecture.rules.json (MSBuild AdditionalFile),
/// architecture.mmd (Mermaid C4), .c4engine/architecture.dsl (Structurizr),
/// and tests/Architecture.Tests/ArchitectureConformanceTests.g.cs (NetArchTest suite).
/// </summary>
public static class GuardrailGenerator
{
    public static async Task<GeneratedGuardrailPaths> GenerateAsync(
        C4Architecture architecture,
        string repoRoot,
        CancellationToken ct = default)
    {
        var archPath = Path.Combine(repoRoot, "architecture.c4.json");
        var rulesPath = Path.Combine(repoRoot, "architecture.rules.json");
        var mmdPath = Path.Combine(repoRoot, "architecture.mmd");
        var c4EngineDir = Path.Combine(repoRoot, ".c4engine");
        var dslPath = Path.Combine(c4EngineDir, "architecture.dsl");
        var archTestsDir = Path.Combine(repoRoot, "tests", "Architecture.Tests");
        var netArchTestPath = Path.Combine(archTestsDir, "ArchitectureConformanceTests.g.cs");

        Directory.CreateDirectory(c4EngineDir);
        Directory.CreateDirectory(archTestsDir);

        var ruleset = Projectors.CompileRuleset(architecture, SymbolResolver.DefaultForbiddenInfraPrefixes());

        await File.WriteAllTextAsync(archPath, C4JsonSerializer.SerializeArchitecture(architecture), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(rulesPath, C4JsonSerializer.SerializeRuleset(ruleset), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(mmdPath, Projectors.RenderMermaidC4(architecture), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(dslPath, Projectors.RenderStructurizrDsl(architecture), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(netArchTestPath, Projectors.GenerateNetArchTestSuite(architecture), ct).ConfigureAwait(false);

        return new GeneratedGuardrailPaths(archPath, rulesPath, mmdPath, dslPath, netArchTestPath);
    }
}
