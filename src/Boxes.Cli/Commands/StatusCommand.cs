using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// One-shot repository orientation command for LLM agents (`c4 status`).
/// Reports baseline/rules/analyzer/migration-plan state and exact recommended next command.
/// </summary>
public static class StatusCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        var repoRoot = !string.IsNullOrWhiteSpace(slnPath)
            ? (Path.GetDirectoryName(Path.GetFullPath(slnPath)) ?? Directory.GetCurrentDirectory())
            : Directory.GetCurrentDirectory();

        var baselinePath = Path.Combine(repoRoot, "architecture.c4.json");
        var rulesPath = Path.Combine(repoRoot, "architecture.rules.json");
        var mermaidPath = Path.Combine(repoRoot, "architecture.mmd");
        var planPath = Path.Combine(repoRoot, ".c4engine", "migration-plan.json");

        bool hasBaseline = File.Exists(baselinePath);
        bool hasRules = File.Exists(rulesPath);
        bool hasPlan = File.Exists(planPath);

        MigrationPlanStatus planStatus = MigrationPlanStatus.Draft;
        int unresolvedCount = 0;
        int totalObligations = 0;
        string[] openObligationIds = [];

        if (hasPlan)
        {
            var parsedPlan = C4JsonSerializer.DeserializeMigrationPlan(await File.ReadAllTextAsync(planPath).ConfigureAwait(false));
            if (parsedPlan.IsSuccess)
            {
                planStatus = parsedPlan.Value.Status;
                unresolvedCount = parsedPlan.Value.UnresolvedCount.Value;
                totalObligations = parsedPlan.Value.Obligations.Count;
                openObligationIds = parsedPlan.Value.Obligations
                    .Where(o => !o.IsResolved)
                    .Select(o => o.Id.Value)
                    .ToArray();
            }
        }

        int verificationErrors = 0;
        int smellCount = 0;
        int componentCount = 0;
        int relationshipCount = 0;

        if (hasBaseline)
        {
            var parsedArch = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false));
            if (parsedArch.IsSuccess)
            {
                componentCount = parsedArch.Value.System.Containers.Sum(c => c.Components.Count);
                relationshipCount = parsedArch.Value.System.Relationships.Count;
                smellCount = SmellDetector.DetectSmells(parsedArch.Value, UnitInterval.From(0.50m)).Count;

                if (!string.IsNullOrWhiteSpace(slnPath) && !cli.HasFlag("--fast"))
                {
                    var ext = await SolutionExtractor.ExtractFromPathAsync(Path.GetFullPath(slnPath), parsedArch.Value, repoRoot).ConfigureAwait(false);
                    verificationErrors = ext.BaselineVerification?.ErrorCount.Value ?? 0;
                    smellCount = ext.Smells.Count;
                }
            }
        }

        var guidance = AgentUxEngine.RecommendNextStep(
            hasBaseline,
            hasRules,
            hasPlan,
            planStatus,
            NonNegativeCount.From(Math.Min(unresolvedCount, 10_000_000)),
            NonNegativeCount.From(Math.Min(verificationErrors, 10_000_000)),
            NonNegativeCount.From(Math.Min(smellCount, 10_000_000)));

        var slnDisplay = slnPath ?? "<App.sln>";
        var recommendedCmd = guidance.RecommendedCommand.Replace("<App.sln>", slnDisplay, StringComparison.Ordinal);
        if (openObligationIds.Length > 0)
        {
            recommendedCmd = recommendedCmd.Replace("obl-001", openObligationIds[0], StringComparison.Ordinal);
        }

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "status",
            status = guidance.Phase,
            isBlocked = guidance.IsBlocked,
            exitCode = 0,
            repoRoot,
            artifacts = new
            {
                baselineExists = hasBaseline,
                baselinePath = hasBaseline ? baselinePath : null,
                rulesExists = hasRules,
                rulesPath = hasRules ? rulesPath : null,
                mermaidExists = File.Exists(mermaidPath),
                migrationPlanExists = hasPlan,
                migrationPlanStatus = hasPlan ? planStatus.ToString() : null
            },
            metrics = new
            {
                components = componentCount,
                relationships = relationshipCount,
                verificationErrors,
                smells = smellCount,
                totalObligations,
                unresolvedObligations = unresolvedCount,
                openObligationIds
            },
            summary = guidance.Summary,
            nextCommands = new[] { recommendedCmd }
        };

        AgentOutput.Emit(cli, "status", payload, w =>
        {
            w.WriteLine($"-- BOXES STATUS ({guidance.Phase}) -----------------------");
            w.WriteLine($"  Baseline (architecture.c4.json) : {(hasBaseline ? $"present ({componentCount} components, {relationshipCount} edges)" : "missing")}");
            w.WriteLine($"  Ruleset  (architecture.rules.json): {(hasRules ? "present" : "missing")}");
            w.WriteLine($"  MigrationPlan                   : {(hasPlan ? $"{planStatus} ({unresolvedCount}/{totalObligations} unresolved)" : "none")}");
            if (!string.IsNullOrWhiteSpace(slnPath) && !cli.HasFlag("--fast") && hasBaseline)
            {
                w.WriteLine($"  Live Conformance Errors         : {verificationErrors}");
                w.WriteLine($"  Architectural Smells            : {smellCount}");
            }

            w.WriteLine($"  Summary                         : {guidance.Summary}");
            w.WriteLine($"  Next Command                    : {recommendedCmd}");
        });

        return 0;
    }
}
