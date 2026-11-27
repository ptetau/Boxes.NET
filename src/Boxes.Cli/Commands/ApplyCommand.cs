using System;
using System.IO;
using System.Threading.Tasks;
using Boxes.Roslyn.Execution;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Engine 4 CLI: Enforces ReadyToExecute gate and executes Stage A (Deterministic Roslyn/MSBuild),
/// Stage B (Scoped Agent Pass with file sandbox), and Stage C (Guardrails + Verification Gate).
/// </summary>
public static class ApplyCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var planPath = cli.Get("--plan");
        var slnPath = cli.Get("--sln");

        if (string.IsNullOrWhiteSpace(planPath) || string.IsNullOrWhiteSpace(slnPath))
        {
            const string msg = "Missing required options: --plan <migration-plan.json> --sln <App.sln|App.csproj>";
            AgentOutput.Emit(cli, "apply", new { schemaVersion = AgentOutput.SchemaVersion, command = "apply", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var planJson = await File.ReadAllTextAsync(planPath).ConfigureAwait(false);
        var parsedPlan = C4JsonSerializer.DeserializeMigrationPlan(planJson);
        if (!parsedPlan.IsSuccess)
        {
            var err = $"Invalid MigrationPlan: {parsedPlan.Error.Message}";
            AgentOutput.Emit(cli, "apply", new { schemaVersion = AgentOutput.SchemaVersion, command = "apply", status = "error", exitCode = 2, error = err },
                w => w.WriteLine(err), isError: true);
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = cli.Get("--repo-root") is { Length: > 0 } r
            ? Path.GetFullPath(r)
            : (Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory());

        ICodingAgentRunner agentRunner = cli.Get("--agent-cmd") is { Length: > 0 } cmd
            ? new CommandLineCodingAgentRunner(cmd)
            : new NoOpCodingAgentRunner();

        var options = new MigrationRunOptions(
            SolutionOrProjectPath: fullSln,
            RepoRoot: repoRoot,
            CreateGitCheckpoint: cli.HasFlag("--git-checkpoint"),
            RunDotnetTest: cli.HasFlag("--run-tests"));

        var result = await MigrationRunner.RunAsync(parsedPlan.Value, options, agentRunner).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var nextCmd = result.Error.Code == Boxes.Core.Domain.ArchitectureErrorCode.UnresolvedObligationsRemaining
                ? $"c4 status --sln {slnPath} --format json"
                : $"c4 verify --sln {slnPath} --format elm";

            AgentOutput.Emit(cli, "apply", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "apply",
                status = "blocked",
                exitCode = 1,
                errorCode = result.Error.Code.ToString(),
                error = result.Error.Message,
                nextCommands = new[] { nextCmd }
            }, w => w.WriteLine($"APPLY BLOCKED/FAILED [{result.Error.Code}]: {result.Error.Message}"), isError: true);

            return 1;
        }

        var run = result.Value;
        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "apply",
            status = run.VerifiedPlan.Status.ToString(),
            exitCode = 0,
            planId = run.VerifiedPlan.PlanId,
            stageADeterministicOps = run.StageA.AppliedOperations.Count,
            stageBObligationsExecuted = run.StageB.ExecutedObligations.Count,
            guardrails = new
            {
                architectureJson = run.Guardrails.ArchitectureJsonPath,
                rulesJson = run.Guardrails.RulesJsonPath,
                mermaid = run.Guardrails.MermaidPath,
                netArchTest = run.Guardrails.NetArchTestPath
            },
            postCondition = new
            {
                isConformant = run.PostConditionReport.IsConformant,
                errors = run.PostConditionReport.ErrorCount.Value,
                warnings = run.PostConditionReport.WarningCount.Value
            },
            nextCommands = new[] { $"c4 doctor --sln {slnPath} --format json" }
        };

        AgentOutput.Emit(cli, "apply", payload, w =>
        {
            w.WriteLine($"SUCCESS: MigrationPlan '{run.VerifiedPlan.PlanId}' reached status '{run.VerifiedPlan.Status}'.");
            w.WriteLine($"  Stage A Deterministic Ops : {run.StageA.AppliedOperations.Count}");
            w.WriteLine($"  Stage B Obligations Run   : {run.StageB.ExecutedObligations.Count}");
            w.WriteLine($"  Guardrails Emitted        : {run.Guardrails.RulesJsonPath}, {run.Guardrails.NetArchTestPath}");
            w.WriteLine($"  Post-Condition Verify     : Conformant={run.PostConditionReport.IsConformant} (Errors={run.PostConditionReport.ErrorCount.Value}, Warnings={run.PostConditionReport.WarningCount.Value})");
        });

        return 0;
    }
}
