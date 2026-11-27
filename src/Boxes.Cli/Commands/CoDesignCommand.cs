using System;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Verifiable.Contracts;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Engine 2 CLI: Human-Agent Co-Design Studio with automated smell report,
/// atomic C4 schema mutations, and live blast-radius preview on every edit.
/// Supports interactive REPL or deterministic --script execution.
/// </summary>
public static class CoDesignCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var flags = Program.ParseFlags(args);
        if (!flags.TryGetValue("--sln", out var slnPath) || string.IsNullOrWhiteSpace(slnPath))
        {
            Console.Error.WriteLine("Missing required option: --sln <path>");
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory();
        var outPath = flags.TryGetValue("--out", out var o) && !string.IsNullOrWhiteSpace(o)
            ? Path.GetFullPath(o)
            : Path.Combine(repoRoot, "architecture.c4.json");

        C4Architecture? baseline = null;
        if (File.Exists(outPath))
        {
            var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(outPath).ConfigureAwait(false));
            if (parsed.IsSuccess)
            {
                baseline = parsed.Value;
            }
        }

        var extraction = await SolutionExtractor.ExtractFromPathAsync(fullSln, baseline, repoRoot).ConfigureAwait(false);
        var v1 = extraction.DerivedArchitecture;
        var draft = v1;

        Console.WriteLine("=== Boxes.NET Human-Agent Co-Design Studio ===");
        PrintSmells(draft);
        Console.WriteLine("Commands: smells | metrics | preview | add-component | rename-component | move-component | split-component | merge-components | add-rel | sever-rel | invert-dep | save [path] | quit");

        string[]? scriptLines = null;
        if (flags.TryGetValue("--script", out var scriptPath) && !string.IsNullOrWhiteSpace(scriptPath))
        {
            scriptLines = await File.ReadAllLinesAsync(scriptPath).ConfigureAwait(false);
        }

        int scriptIdx = 0;
        while (true)
        {
            string? line;
            if (scriptLines is not null)
            {
                if (scriptIdx >= scriptLines.Length)
                {
                    break;
                }

                line = scriptLines[scriptIdx++];
                if (!string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
                {
                    Console.WriteLine($"c4-codesign> {line.Trim()}");
                }
            }
            else
            {
                Console.Write("c4-codesign> ");
                line = Console.ReadLine();
                if (line is null)
                {
                    break;
                }
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var verb = parts[0].ToLowerInvariant();

            if (verb is "quit" or "exit")
            {
                break;
            }

            if (verb == "smells")
            {
                PrintSmells(draft);
                continue;
            }

            if (verb == "metrics")
            {
                foreach (var m in SmellDetector.ComputeAllCouplingMetrics(draft))
                {
                    Console.WriteLine($"  {m.ComponentId.Value,-32} Ca={m.AfferentCoupling.Value,3} Ce={m.EfferentCoupling.Value,3} I={m.Instability.Value.ToString("0.0000", CultureInfo.InvariantCulture)}");
                }

                continue;
            }

            if (verb == "preview")
            {
                PrintBlastRadius(v1, draft, extraction.ObservedReferences);
                continue;
            }

            if (verb == "save")
            {
                var saveTarget = parts.Length > 1 ? Path.GetFullPath(parts[1]) : outPath;
                Directory.CreateDirectory(Path.GetDirectoryName(saveTarget)!);
                await File.WriteAllTextAsync(saveTarget, C4JsonSerializer.SerializeArchitecture(draft)).ConfigureAwait(false);
                Console.WriteLine($"Saved target C4_v2 architecture to '{saveTarget}'.");
                continue;
            }

            var mutated = ApplyCommand(draft, parts);
            if (!mutated.IsSuccess)
            {
                Console.Error.WriteLine($"  Mutation rejected [{mutated.Error.Code}]: {mutated.Error.Message}");
                continue;
            }

            draft = mutated.Value;
            Console.WriteLine("  Mutation applied.");
            PrintBlastRadius(v1, draft, extraction.ObservedReferences);
        }

        return 0;
    }

    private static Result<C4Architecture, ArchitectureError> ApplyCommand(C4Architecture draft, string[] parts)
    {
        var verb = parts[0].ToLowerInvariant();
        return verb switch
        {
            "add-component" when parts.Length >= 6 =>
                CoDesignEngine.AddComponent(
                    draft,
                    ContainerId.From(parts[1]),
                    new C4Component(
                        ComponentId.From(parts[2]),
                        DisplayName.From(parts[3]),
                        Enum.TryParse<ComponentStereotype>(parts[4], true, out var st) ? st : ComponentStereotype.DomainCore,
                        new ComponentMapping(ImmutableList.Create(NamespacePrefix.From(parts[5])), null),
                        new ComponentRules(st != ComponentStereotype.DomainCore, ImmutableList<ComponentStereotype>.Empty))),

            "rename-component" when parts.Length >= 3 =>
                CoDesignEngine.RenameComponent(
                    draft,
                    ComponentId.From(parts[1]),
                    DisplayName.From(parts[2]),
                    parts.Length >= 4 ? NamespacePrefix.From(parts[3]) : null),

            "move-component" when parts.Length >= 3 =>
                CoDesignEngine.MoveComponent(
                    draft,
                    ComponentId.From(parts[1]),
                    ContainerId.From(parts[2]),
                    parts.Length >= 4 ? NamespacePrefix.From(parts[3]) : null),

            "split-component" when parts.Length >= 6 =>
                CoDesignEngine.SplitComponent(
                    draft,
                    ComponentId.From(parts[1]),
                    new C4Component(
                        ComponentId.From(parts[2]),
                        DisplayName.From(parts[3]),
                        Enum.TryParse<ComponentStereotype>(parts[4], true, out var spSt) ? spSt : ComponentStereotype.DomainCore,
                        new ComponentMapping(ImmutableList.Create(NamespacePrefix.From(parts[5])), null),
                        new ComponentRules(spSt != ComponentStereotype.DomainCore, ImmutableList<ComponentStereotype>.Empty))),

            "merge-components" when parts.Length >= 3 =>
                CoDesignEngine.MergeComponents(draft, ComponentId.From(parts[1]), ComponentId.From(parts[2])),

            "add-rel" when parts.Length >= 4 =>
                CoDesignEngine.AddRelationship(
                    draft,
                    RelationshipId.From(parts[1]),
                    ComponentId.From(parts[2]),
                    ComponentId.From(parts[3]),
                    parts.Length >= 5 ? parts[4] : "InProcess / Synchronous",
                    ImmutableList.Create(AllowedSymbolKind.Interface, AllowedSymbolKind.Record, AllowedSymbolKind.Enum)),

            "sever-rel" when parts.Length >= 3 =>
                CoDesignEngine.SeverRelationship(draft, ComponentId.From(parts[1]), ComponentId.From(parts[2])),

            "invert-dep" when parts.Length >= 4 =>
                CoDesignEngine.InvertDependency(draft, ComponentId.From(parts[1]), ComponentId.From(parts[2]), RelationshipId.From(parts[3])),

            _ => Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Invalid command syntax: '{string.Join(' ', parts)}'"))
        };
    }

    private static void PrintSmells(C4Architecture arch)
    {
        var smells = SmellDetector.DetectSmells(arch, UnitInterval.From(0.50m));
        if (smells.Count == 0)
        {
            Console.WriteLine("Smells: None detected.");
            return;
        }

        Console.WriteLine($"Detected Smells ({smells.Count}):");
        foreach (var s in smells)
        {
            Console.WriteLine($"  - [{s.Kind}] {s.Summary}");
            Console.WriteLine($"    Recommendation: {s.Recommendation}");
        }
    }

    private static void PrintBlastRadius(
        C4Architecture v1,
        C4Architecture draft,
        ImmutableList<ObservedReference> observed)
    {
        var blast = CoDesignEngine.ComputeBlastRadius(v1, draft, observed);
        Console.WriteLine(
            $"  [Blast Radius] Deterministic moves: {blast.DeterministicMoveCount.Value} | " +
            $"Severed edges: {blast.SeveredEdgeCount.Value} | " +
            $"Affected C# call sites: {blast.AffectedCallSiteCount.Value} | " +
            $"Unresolved obligations: {blast.UnresolvedObligationCount.Value}");
    }
}
