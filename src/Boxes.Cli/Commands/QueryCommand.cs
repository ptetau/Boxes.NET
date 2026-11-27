using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Token-efficient architectural query engine for LLM agents (`c4 query`):
/// inspect components, incoming/outgoing dependencies, cycles, smells, or exact call sites
/// without loading full architecture JSON files into agent context.
/// </summary>
public static class QueryCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        var baselinePath = cli.Get("--baseline");

        C4Architecture? arch = null;
        ImmutableList<ObservedReference> observed = ImmutableList<ObservedReference>.Empty;

        if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
        {
            var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false));
            if (!parsed.IsSuccess)
            {
                AgentOutput.Emit(cli, "query", new { schemaVersion = AgentOutput.SchemaVersion, command = "query", status = "error", exitCode = 2, error = parsed.Error.Message },
                    w => w.WriteLine(parsed.Error.Message), isError: true);
                return 2;
            }

            arch = parsed.Value;
        }

        if (!string.IsNullOrWhiteSpace(slnPath))
        {
            var ext = await SolutionExtractor.ExtractFromPathAsync(Path.GetFullPath(slnPath), arch).ConfigureAwait(false);
            arch = ext.DerivedArchitecture;
            observed = ext.ObservedReferences;
        }
        else if (arch is null)
        {
            var defaultBaseline = Path.Combine(Directory.GetCurrentDirectory(), "architecture.c4.json");
            if (File.Exists(defaultBaseline))
            {
                var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(defaultBaseline).ConfigureAwait(false));
                if (parsed.IsSuccess) arch = parsed.Value;
            }
        }

        if (!arch.HasValue)
        {
            const string msg = "Provide --sln <App.sln> or --baseline <architecture.c4.json> (or run inside a directory containing architecture.c4.json).";
            AgentOutput.Emit(cli, "query", new { schemaVersion = AgentOutput.SchemaVersion, command = "query", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var model = arch.Value;

        // 1. --cycles
        if (cli.HasFlag("--cycles"))
        {
            var cycles = AgentUxEngine.FindBidirectionalCycles(model);
            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "query",
                query = "cycles",
                status = "ok",
                exitCode = 0,
                count = cycles.Count,
                cycles = cycles.Select(c => new { first = c.First.Value, second = c.Second.Value }).ToArray()
            };
            AgentOutput.Emit(cli, "query", payload, w =>
            {
                w.WriteLine($"Bidirectional Cycles ({cycles.Count}):");
                foreach (var c in cycles) w.WriteLine($"  - {c.First.Value} <-> {c.Second.Value}");
            });
            return 0;
        }

        // 2. --smells
        if (cli.HasFlag("--smells"))
        {
            var smells = SmellDetector.DetectSmells(model, UnitInterval.From(0.50m));
            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "query",
                query = "smells",
                status = "ok",
                exitCode = 0,
                count = smells.Count,
                smells = smells.Take(cli.MaxItems).Select(s => new
                {
                    kind = s.Kind.ToString(),
                    sourceId = s.SourceComponentId.Value,
                    targetId = s.TargetComponentId?.Value,
                    summary = s.Summary,
                    recommendation = s.Recommendation
                }).ToArray()
            };
            AgentOutput.Emit(cli, "query", payload, w =>
            {
                w.WriteLine($"Architectural Smells ({smells.Count}):");
                foreach (var s in smells.Take(cli.MaxItems))
                {
                    w.WriteLine($"  [{s.Kind}] {s.Summary}");
                    w.WriteLine($"    Fix: {s.Recommendation}");
                }
            });
            return 0;
        }

        // 3. --who-depends-on <componentId>
        if (cli.Get("--who-depends-on") is { Length: > 0 } targetRaw)
        {
            if (!TryValidateComponentId(cli, model, targetRaw, out var compId)) return 2;
            var incoming = AgentUxEngine.FindDependentsOf(model, compId);
            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "query",
                query = "who-depends-on",
                targetComponentId = compId.Value,
                status = "ok",
                exitCode = 0,
                count = incoming.Count,
                dependents = incoming.Select(r => new
                {
                    sourceId = r.SourceId.Value,
                    relationshipId = r.Id.Value,
                    callSiteCount = r.Telemetry.CallSiteCount.Value,
                    connascence = r.Telemetry.ConnascenceLevel.ToString()
                }).ToArray()
            };
            AgentOutput.Emit(cli, "query", payload, w =>
            {
                w.WriteLine($"Components depending on '{compId.Value}' ({incoming.Count}):");
                foreach (var r in incoming) w.WriteLine($"  - {r.SourceId.Value} (calls={r.Telemetry.CallSiteCount.Value}, conn={r.Telemetry.ConnascenceLevel})");
            });
            return 0;
        }

        // 4. --dependencies-of <componentId>
        if (cli.Get("--dependencies-of") is { Length: > 0 } sourceRaw)
        {
            if (!TryValidateComponentId(cli, model, sourceRaw, out var compId)) return 2;
            var outgoing = AgentUxEngine.FindDependenciesOf(model, compId);
            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "query",
                query = "dependencies-of",
                sourceComponentId = compId.Value,
                status = "ok",
                exitCode = 0,
                count = outgoing.Count,
                dependencies = outgoing.Select(r => new
                {
                    targetId = r.TargetId.Value,
                    relationshipId = r.Id.Value,
                    callSiteCount = r.Telemetry.CallSiteCount.Value,
                    connascence = r.Telemetry.ConnascenceLevel.ToString(),
                    allowedSymbolKinds = r.AllowedSymbolKinds.Select(k => k.ToString()).ToArray()
                }).ToArray()
            };
            AgentOutput.Emit(cli, "query", payload, w =>
            {
                w.WriteLine($"Dependencies of '{compId.Value}' ({outgoing.Count}):");
                foreach (var r in outgoing) w.WriteLine($"  - {r.TargetId.Value} (calls={r.Telemetry.CallSiteCount.Value}, conn={r.Telemetry.ConnascenceLevel})");
            });
            return 0;
        }

        // 5. --call-sites <sourceId> --to <targetId> (or --call-sites "src->tgt")
        if (cli.Get("--call-sites") is { Length: > 0 } callSitesArg)
        {
            string srcRaw, tgtRaw;
            if (callSitesArg.Contains("->", StringComparison.Ordinal))
            {
                var split = callSitesArg.Split("->", 2);
                srcRaw = split[0].Trim();
                tgtRaw = split[1].Trim();
            }
            else
            {
                srcRaw = callSitesArg;
                tgtRaw = cli.Get("--to") ?? (cli.Positionals.Count > 0 ? cli.Positionals[0] : string.Empty);
            }

            if (!TryValidateComponentId(cli, model, srcRaw, out var srcId)
                || !TryValidateComponentId(cli, model, tgtRaw, out var tgtId))
            {
                return 2;
            }

            var sites = MigrationPlanner.CollectViolationSites(model, observed, srcId, tgtId);
            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "query",
                query = "call-sites",
                sourceId = srcId.Value,
                targetId = tgtId.Value,
                status = "ok",
                exitCode = 0,
                count = sites.Count,
                sites = sites.Take(cli.MaxItems).Select(s => new
                {
                    filePath = s.FilePath,
                    line = s.Line.Value,
                    caller = s.CallerSymbol,
                    target = s.TargetSymbol,
                    kind = s.TargetSymbolKind.ToString(),
                    connascence = s.Connascence.ToString(),
                    snippet = s.Snippet
                }).ToArray()
            };
            AgentOutput.Emit(cli, "query", payload, w =>
            {
                w.WriteLine($"Call sites from '{srcId.Value}' -> '{tgtId.Value}' ({sites.Count}):");
                foreach (var s in sites.Take(cli.MaxItems))
                {
                    w.WriteLine($"  - {s.FilePath}:{s.Line.Value} [{s.Connascence}] {s.CallerSymbol} -> {s.TargetSymbol}");
                }
            });
            return 0;
        }

        // Default: --components summary (compact symbol/component catalog + instability metrics)
        var metrics = SmellDetector.ComputeAllCouplingMetrics(model).ToDictionary(m => m.ComponentId, m => m);
        var comps = model.System.Containers
            .SelectMany(cnt => cnt.Components.Select(comp => new
            {
                id = comp.Id.Value,
                name = comp.Name.Value,
                containerId = cnt.Id.Value,
                assembly = cnt.Mapping.AssemblyName.Value,
                stereotype = comp.Stereotype.ToString(),
                allowExternalInfra = comp.Rules.AllowExternalInfra,
                rootNamespaces = comp.Mapping.RootNamespaces.Select(n => n.Value).ToArray(),
                ca = metrics.TryGetValue(comp.Id, out var m) ? m.AfferentCoupling.Value : 0,
                ce = metrics.TryGetValue(comp.Id, out var m2) ? m2.EfferentCoupling.Value : 0,
                instability = metrics.TryGetValue(comp.Id, out var m3) ? m3.Instability.Value : 0m
            }))
            .OrderBy(c => c.id, StringComparer.Ordinal)
            .ToArray();

        AgentOutput.Emit(cli, "query", new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "query",
            query = "components",
            status = "ok",
            exitCode = 0,
            count = comps.Length,
            components = comps
        }, w =>
        {
            w.WriteLine($"Components ({comps.Length}):");
            foreach (var c in comps)
            {
                w.WriteLine($"  - {c.id,-32} [{c.stereotype,-21}] Ca={c.ca,2} Ce={c.ce,2} I={c.instability:0.00} ({string.Join(", ", c.rootNamespaces)})");
            }
        });

        return 0;
    }

    private static bool TryValidateComponentId(
        CliArgs cli,
        C4Architecture model,
        string rawId,
        out ComponentId componentId)
    {
        var parsed = ComponentId.TryFrom(rawId);
        if (parsed.IsValid && ConformanceVerifier.FindComponent(model, parsed.Value).HasValue)
        {
            componentId = parsed.Value;
            return true;
        }

        var all = AgentUxEngine.CollectAllComponentIds(model);
        var suggestion = AgentUxEngine.SuggestClosestId(rawId, all);
        var msg = suggestion is not null
            ? $"Unknown component '{rawId}'. Did you mean '{suggestion}'?"
            : $"Unknown component '{rawId}'. Available components: {string.Join(", ", all)}.";

        AgentOutput.Emit(cli, "query", new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "query",
            status = "error",
            exitCode = 2,
            error = msg,
            suggestion,
            validComponentIds = all.ToArray()
        }, w => w.WriteLine(msg), isError: true);

        componentId = default;
        return false;
    }
}
