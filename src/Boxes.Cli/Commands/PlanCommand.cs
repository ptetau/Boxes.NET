using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Planning;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Engine 3 CLI: Computes Diff(C4_v1, C4_v2), slices Minimal AST Contexts,
/// runs interactive or scripted obligation prompt compilation until ReadyToExecute,
/// and writes .c4engine/migration-plan.json + .c4engine/prompts/obl-xxx.md.
/// </summary>
public static class PlanCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var fromPath = cli.Get("--from");
        var toPath = cli.Get("--to");

        if (string.IsNullOrWhiteSpace(fromPath) || string.IsNullOrWhiteSpace(toPath))
        {
            const string msg = "Missing required options: --from <C4_v1.json> --to <C4_v2.json>";
            AgentOutput.Emit(cli, "plan", new { schemaVersion = AgentOutput.SchemaVersion, command = "plan", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var v1Res = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(fromPath).ConfigureAwait(false));
        var v2Res = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(toPath).ConfigureAwait(false));
        if (!v1Res.IsSuccess || !v2Res.IsSuccess)
        {
            var err = $"Failed to load C4 architectures: {(v1Res.IsSuccess ? v2Res.Error.Message : v1Res.Error.Message)}";
            AgentOutput.Emit(cli, "plan", new { schemaVersion = AgentOutput.SchemaVersion, command = "plan", status = "error", exitCode = 2, error = err },
                w => w.WriteLine(err), isError: true);
            return 2;
        }

        var observed = ImmutableList<ObservedReference>.Empty;
        var slnPath = cli.Get("--sln");
        if (!string.IsNullOrWhiteSpace(slnPath))
        {
            var ext = await SolutionExtractor.ExtractFromPathAsync(Path.GetFullPath(slnPath), v1Res.Value).ConfigureAwait(false);
            observed = ext.ObservedReferences;
        }

        var plan = MigrationPlanner.ComputeMigrationPlan("plan-001", v1Res.Value, v2Res.Value, observed);

        if (!string.IsNullOrWhiteSpace(slnPath) && plan.Obligations.Count > 0)
        {
            plan = await AstContextSlicer.EnrichPlanWithSlicesAsync(plan, slnPath).ConfigureAwait(false);
        }

        var resolvePath = cli.Get("--resolve");
        if (!string.IsNullOrWhiteSpace(resolvePath))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(resolvePath).ConfigureAwait(false));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in doc.RootElement.EnumerateArray())
                {
                    var pkgRes = C4JsonSerializer.DeserializePromptPackage(elem.GetRawText());
                    if (!pkgRes.IsSuccess)
                    {
                        var err = $"Invalid prompt package in '{resolvePath}': {pkgRes.Error.Message}";
                        AgentOutput.Emit(cli, "plan", new { schemaVersion = AgentOutput.SchemaVersion, command = "plan", status = "error", exitCode = 2, error = err },
                            w => w.WriteLine(err), isError: true);
                        return 2;
                    }

                    var attached = MigrationPlanner.AttachResolutionPrompt(plan, pkgRes.Value);
                    if (!attached.IsSuccess)
                    {
                        var err = $"Failed attaching prompt: {attached.Error.Message}";
                        AgentOutput.Emit(cli, "plan", new { schemaVersion = AgentOutput.SchemaVersion, command = "plan", status = "error", exitCode = 2, error = err },
                            w => w.WriteLine(err), isError: true);
                        return 2;
                    }

                    plan = attached.Value;
                }
            }
        }
        else if (!cli.HasFlag("--non-interactive") && !cli.IsAgentMode && cli.GetFormat() != OutputFormat.Json && plan.UnresolvedCount.Value > 0)
        {
            foreach (var obl in plan.Obligations.Where(o => !o.IsResolved).ToList())
            {
                Console.WriteLine();
                Console.WriteLine($"=== Obligation {obl.Id.Value}: {obl.SourceComponentId.Value} -> {obl.TargetComponentId.Value} ({obl.ReasonKind}) ===");
                Console.WriteLine($"Violation sites: {obl.ViolationSites.Count}");
                foreach (var site in obl.ViolationSites.Take(5))
                {
                    Console.WriteLine($"  - {site.FilePath}:{site.Line.Value} ({site.CallerSymbol} -> {site.TargetSymbol})");
                }

                var suggestions = PromptCompiler.SuggestDecouplingPatterns(obl);
                Console.WriteLine("Suggested patterns:");
                for (int i = 0; i < suggestions.Count; i++)
                {
                    Console.WriteLine($"  [{i + 1}] {suggestions[i].Pattern}: {suggestions[i].Rationale}");
                }

                Console.Write("Select pattern [1..N] (Enter to skip): ");
                var choice = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(choice)) continue;

                int idx = int.TryParse(choice, out var n) && n >= 1 && n <= suggestions.Count ? n - 1 : 0;
                var pattern = suggestions[idx].Pattern;

                Console.Write("Enter execution prompt instructions: ");
                var promptText = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(promptText)) continue;

                var compiled = PromptCompiler.CompilePromptPackage(
                    obl, pattern, ImmutableList<ScaffoldContract>.Empty,
                    ImmutableList<string>.Empty, ImmutableList<string>.Empty, promptText);
                if (compiled.IsSuccess)
                {
                    var attached = MigrationPlanner.AttachResolutionPrompt(plan, compiled.Value);
                    if (attached.IsSuccess) plan = attached.Value;
                }
            }
        }

        var outPath = cli.Get("--out") is { Length: > 0 } o
            ? Path.GetFullPath(o)
            : Path.Combine(Directory.GetCurrentDirectory(), ".c4engine", "migration-plan.json");

        var planDir = Path.GetDirectoryName(outPath)!;
        var promptsDir = Path.Combine(planDir, "prompts");
        Directory.CreateDirectory(planDir);
        Directory.CreateDirectory(promptsDir);

        await File.WriteAllTextAsync(outPath, C4JsonSerializer.SerializeMigrationPlan(plan)).ConfigureAwait(false);

        foreach (var obl in plan.Obligations)
        {
            if (obl.ResolutionPrompt is { } pkg)
            {
                var mdPath = Path.Combine(promptsDir, $"{obl.Id.Value}.md");
                await File.WriteAllTextAsync(mdPath, PromptCompiler.RenderPromptMarkdown(obl, pkg)).ConfigureAwait(false);
            }
        }

        var openObls = plan.Obligations.Where(o => !o.IsResolved).ToArray();
        var nextCommands = plan.Status == MigrationPlanStatus.ReadyToExecute
            ? new[] { $"c4 apply --plan {outPath} --sln {slnPath ?? "<App.sln>"}" }
            : openObls.Select(o =>
            {
                var suggested = PromptCompiler.SuggestDecouplingPatterns(o).FirstOrDefault().Pattern;
                return $"c4 resolve --plan {outPath} --obligation {o.Id.Value} --pattern {suggested} --prompt \"<decoupling instructions>\"";
            }).ToArray();

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "plan",
            status = plan.Status.ToString(),
            exitCode = 0,
            planPath = outPath,
            deterministicOperationCount = plan.DeterministicOperations.Count,
            totalObligations = plan.Obligations.Count,
            unresolvedObligations = plan.UnresolvedCount.Value,
            obligations = plan.Obligations.Select(o => new
            {
                id = o.Id.Value,
                sourceComponentId = o.SourceComponentId.Value,
                targetComponentId = o.TargetComponentId.Value,
                reasonKind = o.ReasonKind.ToString(),
                isResolved = o.IsResolved,
                violationSiteCount = o.ViolationSites.Count,
                hasAstSlice = o.ContextSlice.HasValue,
                suggestedPatterns = PromptCompiler.SuggestDecouplingPatterns(o).Select(s => s.Pattern.ToString()).ToArray()
            }).ToArray(),
            nextCommands
        };

        AgentOutput.Emit(cli, "plan", payload, w =>
        {
            w.WriteLine($"MigrationPlan written to '{outPath}':");
            w.WriteLine($"  Status                  : {plan.Status}");
            w.WriteLine($"  Deterministic Ops       : {plan.DeterministicOperations.Count}");
            w.WriteLine($"  Total Obligations       : {plan.Obligations.Count}");
            w.WriteLine($"  Unresolved Obligations  : {plan.UnresolvedCount.Value}");
            if (nextCommands.Length > 0)
            {
                w.WriteLine($"  Next Command            : {nextCommands[0]}");
            }
        });

        return 0;
    }
}
