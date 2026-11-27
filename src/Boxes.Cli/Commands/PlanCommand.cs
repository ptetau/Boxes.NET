using System;
using System.Collections.Generic;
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
        var flags = Program.ParseFlags(args);
        if (!flags.TryGetValue("--from", out var fromPath) || string.IsNullOrWhiteSpace(fromPath)
            || !flags.TryGetValue("--to", out var toPath) || string.IsNullOrWhiteSpace(toPath))
        {
            Console.Error.WriteLine("Missing required options: --from <C4_v1.json> --to <C4_v2.json>");
            return 2;
        }

        var v1Res = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(fromPath).ConfigureAwait(false));
        var v2Res = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(toPath).ConfigureAwait(false));
        if (!v1Res.IsSuccess || !v2Res.IsSuccess)
        {
            Console.Error.WriteLine($"Failed to load C4 architectures: {(v1Res.IsSuccess ? v2Res.Error.Message : v1Res.Error.Message)}");
            return 2;
        }

        var observed = ImmutableList<ObservedReference>.Empty;
        string? slnPath = flags.TryGetValue("--sln", out var s) ? s : null;
        if (!string.IsNullOrWhiteSpace(slnPath))
        {
            var ext = await SolutionExtractor.ExtractFromPathAsync(slnPath, v1Res.Value).ConfigureAwait(false);
            observed = ext.ObservedReferences;
        }

        var plan = MigrationPlanner.ComputeMigrationPlan("plan-001", v1Res.Value, v2Res.Value, observed);

        if (!string.IsNullOrWhiteSpace(slnPath) && plan.Obligations.Count > 0)
        {
            plan = await AstContextSlicer.EnrichPlanWithSlicesAsync(plan, slnPath).ConfigureAwait(false);
        }

        // Optional batch resolution file (--resolve prompts.json containing array of ResolutionPromptPackage).
        if (flags.TryGetValue("--resolve", out var resolvePath) && !string.IsNullOrWhiteSpace(resolvePath))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(resolvePath).ConfigureAwait(false));
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in doc.RootElement.EnumerateArray())
                {
                    var pkgRes = C4JsonSerializer.DeserializePromptPackage(elem.GetRawText());
                    if (!pkgRes.IsSuccess)
                    {
                        Console.Error.WriteLine($"Invalid prompt package in '{resolvePath}': {pkgRes.Error.Message}");
                        return 2;
                    }

                    var attached = MigrationPlanner.AttachResolutionPrompt(plan, pkgRes.Value);
                    if (!attached.IsSuccess)
                    {
                        Console.Error.WriteLine($"Failed attaching prompt: {attached.Error.Message}");
                        return 2;
                    }

                    plan = attached.Value;
                }
            }
        }
        else if (!flags.ContainsKey("--non-interactive") && plan.UnresolvedCount.Value > 0)
        {
            // Interactive obligation prompt compilation loop.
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
                if (string.IsNullOrWhiteSpace(choice))
                {
                    continue;
                }

                int idx = int.TryParse(choice, out var n) && n >= 1 && n <= suggestions.Count ? n - 1 : 0;
                var pattern = suggestions[idx].Pattern;

                Console.Write("Enter execution prompt instructions: ");
                var promptText = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(promptText))
                {
                    continue;
                }

                var compiled = PromptCompiler.CompilePromptPackage(
                    obl,
                    pattern,
                    ImmutableList<ScaffoldContract>.Empty,
                    ImmutableList<string>.Empty,
                    ImmutableList<string>.Empty,
                    promptText);

                if (compiled.IsSuccess)
                {
                    var attached = MigrationPlanner.AttachResolutionPrompt(plan, compiled.Value);
                    if (attached.IsSuccess)
                    {
                        plan = attached.Value;
                    }
                }
            }
        }

        var outPath = flags.TryGetValue("--out", out var o) && !string.IsNullOrWhiteSpace(o)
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

        Console.WriteLine($"MigrationPlan written to '{outPath}':");
        Console.WriteLine($"  Status                  : {plan.Status}");
        Console.WriteLine($"  Deterministic Ops       : {plan.DeterministicOperations.Count}");
        Console.WriteLine($"  Total Obligations       : {plan.Obligations.Count}");
        Console.WriteLine($"  Unresolved Obligations  : {plan.UnresolvedCount.Value}");

        return 0;
    }
}
