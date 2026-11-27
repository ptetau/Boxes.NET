using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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
/// Stateless, one-shot atomic C4 mutation command for LLM agents (`c4 mutate`):
/// replaces interactive REPLs with repeatable `--op "..."` flags, returning exact
/// Blast-Radius Preview, Smell Delta, and Damerau-Levenshtein "Did you mean ...?" hints on typos.
/// </summary>
public static class MutateCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var inPath = cli.Get("--in");
        var outPath = cli.Get("--out") ?? inPath;
        var ops = cli.GetAll("--op");

        if (string.IsNullOrWhiteSpace(inPath) || ops.Count == 0)
        {
            const string usage = "Missing required options: --in <c4_v1.json> --op \"<mutation>\" [--op ...] [--out <c4_v2.json>] [--sln <App.sln>]";
            AgentOutput.Emit(cli, "mutate", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "mutate",
                status = "error",
                exitCode = 2,
                error = usage
            }, w => w.WriteLine(usage), isError: true);
            return 2;
        }

        if (!File.Exists(inPath))
        {
            var err = $"Input C4 architecture file not found: '{inPath}'.";
            AgentOutput.Emit(cli, "mutate", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "mutate",
                status = "error",
                exitCode = 2,
                error = err
            }, w => w.WriteLine(err), isError: true);
            return 2;
        }

        var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(inPath).ConfigureAwait(false));
        if (!parsed.IsSuccess)
        {
            AgentOutput.Emit(cli, "mutate", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "mutate",
                status = "error",
                exitCode = 2,
                error = parsed.Error.Message
            }, w => w.WriteLine($"Invalid C4 JSON: {parsed.Error.Message}"), isError: true);
            return 2;
        }

        var v1 = parsed.Value;
        var smellsBefore = SmellDetector.DetectSmells(v1, UnitInterval.From(0.50m));
        var draft = v1;
        var appliedOps = new List<string>();

        foreach (var rawOp in ops)
        {
            var parts = rawOp.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var mutated = ApplyMutationWithHints(draft, parts, out var suggestion);
            if (!mutated.IsSuccess)
            {
                var errMsg = suggestion is not null
                    ? $"{mutated.Error.Message} Did you mean '{suggestion}'?"
                    : mutated.Error.Message;

                AgentOutput.Emit(cli, "mutate", new
                {
                    schemaVersion = AgentOutput.SchemaVersion,
                    command = "mutate",
                    status = "rejected",
                    exitCode = 2,
                    failedOp = rawOp,
                    errorCode = mutated.Error.Code.ToString(),
                    error = errMsg,
                    suggestion,
                    validComponentIds = AgentUxEngine.CollectAllComponentIds(draft).ToArray(),
                    validContainerIds = AgentUxEngine.CollectAllContainerIds(draft).ToArray()
                }, w =>
                {
                    w.WriteLine($"-- MUTATION REJECTED [{mutated.Error.Code}] ----------------");
                    w.WriteLine($"  Operation : {rawOp}");
                    w.WriteLine($"  Error     : {errMsg}");
                }, isError: true);

                return 2;
            }

            draft = mutated.Value;
            appliedOps.Add(rawOp);
        }

        var observed = ImmutableList<ObservedReference>.Empty;
        var slnPath = cli.Get("--sln");
        if (!string.IsNullOrWhiteSpace(slnPath))
        {
            var ext = await SolutionExtractor.ExtractFromPathAsync(Path.GetFullPath(slnPath), v1).ConfigureAwait(false);
            observed = ext.ObservedReferences;
        }

        var smellsAfter = SmellDetector.DetectSmells(draft, UnitInterval.From(0.50m));
        var blast = CoDesignEngine.ComputeBlastRadius(v1, draft, observed);

        if (!cli.HasFlag("--dry-run"))
        {
            var targetFull = Path.GetFullPath(outPath!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
            await File.WriteAllTextAsync(targetFull, C4JsonSerializer.SerializeArchitecture(draft)).ConfigureAwait(false);
        }

        var nextCmd = $"c4 plan --from {inPath} --to {outPath}" +
                      (!string.IsNullOrWhiteSpace(slnPath) ? $" --sln {slnPath}" : string.Empty) +
                      " --non-interactive --format json";

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "mutate",
            status = cli.HasFlag("--dry-run") ? "dry_run" : "saved",
            exitCode = 0,
            inputPath = inPath,
            outputPath = outPath,
            appliedOperations = appliedOps,
            smellDelta = new
            {
                before = smellsBefore.Count,
                after = smellsAfter.Count,
                remainingSmells = smellsAfter.Select(s => new
                {
                    kind = s.Kind.ToString(),
                    sourceId = s.SourceComponentId.Value,
                    targetId = s.TargetComponentId?.Value,
                    summary = s.Summary
                }).ToArray()
            },
            blastRadius = new
            {
                deterministicMoves = blast.DeterministicMoveCount.Value,
                severedEdges = blast.SeveredEdgeCount.Value,
                affectedCallSites = blast.AffectedCallSiteCount.Value,
                unresolvedObligations = blast.UnresolvedObligationCount.Value
            },
            nextCommands = new[] { nextCmd }
        };

        AgentOutput.Emit(cli, "mutate", payload, w =>
        {
            w.WriteLine($"-- BOXES MUTATE ({appliedOps.Count} ops applied) ---------------");
            foreach (var op in appliedOps) w.WriteLine($"  + {op}");
            w.WriteLine($"  Smells          : {smellsBefore.Count} -> {smellsAfter.Count}");
            w.WriteLine($"  Blast Radius    : moves={blast.DeterministicMoveCount.Value}, severed={blast.SeveredEdgeCount.Value}, callSites={blast.AffectedCallSiteCount.Value}, obligations={blast.UnresolvedObligationCount.Value}");
            if (!cli.HasFlag("--dry-run"))
            {
                w.WriteLine($"  Saved           : {outPath}");
            }

            w.WriteLine($"  Next Command    : {nextCmd}");
        });

        return 0;
    }

    internal static Result<C4Architecture, ArchitectureError> ApplyMutationWithHints(
        C4Architecture draft,
        string[] parts,
        out string? suggestion)
    {
        suggestion = null;
        if (parts.Length == 0)
        {
            return Result<C4Architecture, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, "Empty mutation operation."));
        }

        var verb = parts[0].ToLowerInvariant();
        var result = verb switch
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
                new ArchitectureError(ArchitectureErrorCode.InvalidInput,
                    $"Unknown or incomplete mutation '{string.Join(' ', parts)}'. Valid verbs: add-component, rename-component, move-component, split-component, merge-components, add-rel, sever-rel, invert-dep."))
        };

        if (!result.IsSuccess && result.Error.Code == ArchitectureErrorCode.NotFound && parts.Length >= 2)
        {
            var compIds = AgentUxEngine.CollectAllComponentIds(draft);
            var cntIds = AgentUxEngine.CollectAllContainerIds(draft);
            var allIds = compIds.AddRange(cntIds);

            foreach (var token in parts.Skip(1))
            {
                if (!allIds.Contains(token))
                {
                    suggestion = AgentUxEngine.SuggestClosestId(token, allIds);
                    if (suggestion is not null) break;
                }
            }
        }

        return result;
    }
}
