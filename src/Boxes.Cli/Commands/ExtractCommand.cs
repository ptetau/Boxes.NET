using System;
using System.Globalization;
using System.IO;
using System.Linq;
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
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        if (string.IsNullOrWhiteSpace(slnPath))
        {
            const string msg = "Missing required option: --sln <App.sln|App.csproj>";
            AgentOutput.Emit(cli, "extract", new { schemaVersion = AgentOutput.SchemaVersion, command = "extract", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var outDir = cli.Get("--out-dir") is { Length: > 0 } d
            ? Path.GetFullPath(d)
            : (Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory());

        int gitCommits = 100;
        if (int.TryParse(cli.Get("--git-commits"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCommits))
        {
            gitCommits = parsedCommits;
        }

        C4Architecture? baseline = null;
        var baselinePath = cli.Get("--baseline");
        if (!string.IsNullOrWhiteSpace(baselinePath))
        {
            var json = await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false);
            var parsed = C4JsonSerializer.DeserializeArchitecture(json);
            if (!parsed.IsSuccess)
            {
                var err = $"Failed to parse baseline '{baselinePath}': {parsed.Error.Message}";
                AgentOutput.Emit(cli, "extract", new { schemaVersion = AgentOutput.SchemaVersion, command = "extract", status = "error", exitCode = 2, error = err },
                    w => w.WriteLine(err), isError: true);
                return 2;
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

        string? writtenBaseline = null;
        string? writtenRules = null;
        if (cli.HasFlag("--write-baseline"))
        {
            writtenBaseline = Path.Combine(outDir, "architecture.c4.json");
            writtenRules = Path.Combine(outDir, "architecture.rules.json");
            await File.WriteAllTextAsync(writtenBaseline, C4JsonSerializer.SerializeArchitecture(result.DerivedArchitecture)).ConfigureAwait(false);
            var rules = Projectors.CompileRuleset(result.DerivedArchitecture, SymbolResolver.DefaultForbiddenInfraPrefixes());
            await File.WriteAllTextAsync(writtenRules, C4JsonSerializer.SerializeRuleset(rules)).ConfigureAwait(false);
        }

        var nextCmd = result.Smells.Count > 0
            ? $"c4 query --sln {slnPath} --smells --format json"
            : $"c4 verify --sln {slnPath} --format elm";

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "extract",
            status = "ok",
            exitCode = 0,
            derivedPath,
            mermaidPath,
            baselinePath = writtenBaseline,
            rulesPath = writtenRules,
            containers = result.DerivedArchitecture.System.Containers.Count,
            components = AgentUxEngine.CollectAllComponentIds(result.DerivedArchitecture).Count,
            relationships = result.DerivedArchitecture.System.Relationships.Count,
            observedReferences = result.ObservedReferences.Count,
            couplingMetrics = result.CouplingMetrics.Select(m => new
            {
                componentId = m.ComponentId.Value,
                ca = m.AfferentCoupling.Value,
                ce = m.EfferentCoupling.Value,
                instability = m.Instability.Value
            }).ToArray(),
            smells = result.Smells.Take(cli.MaxItems).Select(s => new
            {
                kind = s.Kind.ToString(),
                sourceId = s.SourceComponentId.Value,
                targetId = s.TargetComponentId?.Value,
                summary = s.Summary,
                recommendation = s.Recommendation
            }).ToArray(),
            unmappedCount = result.UnmappedSymbolDiagnostics.Count,
            nextCommands = new[] { nextCmd }
        };

        AgentOutput.Emit(cli, "extract", payload, w =>
        {
            w.WriteLine($"Extracted C4_v1 from '{slnPath}':");
            w.WriteLine($"  Derived C4-IR : {derivedPath}");
            w.WriteLine($"  Mermaid C4    : {mermaidPath}");
            w.WriteLine($"  Containers    : {result.DerivedArchitecture.System.Containers.Count}");
            w.WriteLine($"  Relationships : {result.DerivedArchitecture.System.Relationships.Count}");
            w.WriteLine($"  Observed Refs : {result.ObservedReferences.Count}");
            w.WriteLine();
            w.WriteLine("Coupling Telemetry (Martin's Instability I = Ce / (Ca + Ce)):");
            foreach (var m in result.CouplingMetrics)
            {
                w.WriteLine($"  - {m.ComponentId.Value,-32} Ca={m.AfferentCoupling.Value,3}  Ce={m.EfferentCoupling.Value,3}  I={m.Instability.Value.ToString("0.0000", CultureInfo.InvariantCulture)}");
            }

            if (result.Smells.Count > 0)
            {
                w.WriteLine();
                w.WriteLine($"Detected Architectural Smells ({result.Smells.Count}):");
                foreach (var smell in result.Smells.Take(cli.MaxItems))
                {
                    w.WriteLine($"  [{smell.Kind}] {smell.Summary}");
                }
            }

            if (result.UnmappedSymbolDiagnostics.Count > 0)
            {
                w.WriteLine();
                w.WriteLine($"Unmapped Symbols ({result.UnmappedSymbolDiagnostics.Count}):");
                foreach (var diag in result.UnmappedSymbolDiagnostics.Take(cli.MaxItems))
                {
                    w.WriteLine($"  {diag}");
                }
            }
        });

        return 0;
    }
}
