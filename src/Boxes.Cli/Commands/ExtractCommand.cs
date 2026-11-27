using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

public static class ExtractCommand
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
        var outDir = flags.TryGetValue("--out-dir", out var d) && !string.IsNullOrWhiteSpace(d)
            ? Path.GetFullPath(d)
            : (Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory());

        int gitCommits = 100;
        if (flags.TryGetValue("--git-commits", out var gc) && int.TryParse(gc, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCommits))
        {
            gitCommits = parsedCommits;
        }

        C4Architecture? baseline = null;
        if (flags.TryGetValue("--baseline", out var baselinePath) && !string.IsNullOrWhiteSpace(baselinePath))
        {
            var json = await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false);
            var parsed = C4JsonSerializer.DeserializeArchitecture(json);
            if (!parsed.IsSuccess)
            {
                Console.Error.WriteLine($"Failed to parse baseline '{baselinePath}': {parsed.Error.Message}");
                return 1;
            }

            baseline = parsed.Value;
        }

        var result = await SolutionExtractor.ExtractFromPathAsync(fullSln, baseline, outDir, gitCommits).ConfigureAwait(false);

        var c4Dir = Path.Combine(outDir, ".c4engine");
        Directory.CreateDirectory(c4Dir);

        var derivedPath = Path.Combine(c4Dir, "architecture.derived.json");
        var mermaidPath = Path.Combine(outDir, "architecture.mmd");
        var dslPath = Path.Combine(c4Dir, "architecture.dsl");

        await File.WriteAllTextAsync(derivedPath, C4JsonSerializer.SerializeArchitecture(result.DerivedArchitecture)).ConfigureAwait(false);
        await File.WriteAllTextAsync(mermaidPath, Projectors.RenderMermaidC4(result.DerivedArchitecture)).ConfigureAwait(false);
        await File.WriteAllTextAsync(dslPath, Projectors.RenderStructurizrDsl(result.DerivedArchitecture)).ConfigureAwait(false);

        if (flags.ContainsKey("--write-baseline"))
        {
            var archPath = Path.Combine(outDir, "architecture.c4.json");
            var rulesPath = Path.Combine(outDir, "architecture.rules.json");
            await File.WriteAllTextAsync(archPath, C4JsonSerializer.SerializeArchitecture(result.DerivedArchitecture)).ConfigureAwait(false);
            var rules = Projectors.CompileRuleset(result.DerivedArchitecture, SymbolResolver.DefaultForbiddenInfraPrefixes());
            await File.WriteAllTextAsync(rulesPath, C4JsonSerializer.SerializeRuleset(rules)).ConfigureAwait(false);
        }

        Console.WriteLine($"Extracted C4_v1 from '{slnPath}':");
        Console.WriteLine($"  Derived C4-IR : {derivedPath}");
        Console.WriteLine($"  Mermaid C4    : {mermaidPath}");
        Console.WriteLine($"  Containers    : {result.DerivedArchitecture.System.Containers.Count}");
        Console.WriteLine($"  Relationships : {result.DerivedArchitecture.System.Relationships.Count}");
        Console.WriteLine($"  Observed Refs : {result.ObservedReferences.Count}");
        Console.WriteLine();
        Console.WriteLine("Coupling Telemetry (Martin's Instability I = Ce / (Ca + Ce)):");
        foreach (var m in result.CouplingMetrics)
        {
            Console.WriteLine($"  - {m.ComponentId.Value,-32} Ca={m.AfferentCoupling.Value,3}  Ce={m.EfferentCoupling.Value,3}  I={m.Instability.Value.ToString("0.0000", CultureInfo.InvariantCulture)}");
        }

        if (result.Smells.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Detected Architectural Smells ({result.Smells.Count}):");
            foreach (var smell in result.Smells)
            {
                Console.WriteLine($"  [{smell.Kind}] {smell.Summary}");
            }
        }

        if (result.UnmappedSymbolDiagnostics.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Unmapped Symbols ({result.UnmappedSymbolDiagnostics.Count}):");
            foreach (var diag in result.UnmappedSymbolDiagnostics)
            {
                Console.WriteLine($"  {diag}");
            }
        }

        return 0;
    }
}
