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
        var flags = Program.ParseFlags(args);
        if (!flags.TryGetValue("--plan", out var planPath) || string.IsNullOrWhiteSpace(planPath)
            || !flags.TryGetValue("--sln", out var slnPath) || string.IsNullOrWhiteSpace(slnPath))
        {
            Console.Error.WriteLine("Missing required options: --plan <migration-plan.json> --sln <App.sln|App.csproj>");
            return 2;
        }

        var planJson = await File.ReadAllTextAsync(planPath).ConfigureAwait(false);
        var parsedPlan = C4JsonSerializer.DeserializeMigrationPlan(planJson);
        if (!parsedPlan.IsSuccess)
        {
            Console.Error.WriteLine($"Invalid MigrationPlan: {parsedPlan.Error.Message}");
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = flags.TryGetValue("--repo-root", out var r) && !string.IsNullOrWhiteSpace(r)
            ? Path.GetFullPath(r)
            : (Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory());

        ICodingAgentRunner agentRunner = flags.TryGetValue("--agent-cmd", out var cmd) && !string.IsNullOrWhiteSpace(cmd)
            ? new CommandLineCodingAgentRunner(cmd)
            : new NoOpCodingAgentRunner();

        var options = new MigrationRunOptions(
            SolutionOrProjectPath: fullSln,
            RepoRoot: repoRoot,
            CreateGitCheckpoint: flags.ContainsKey("--git-checkpoint"),
            RunDotnetTest: flags.ContainsKey("--run-tests"));

        var result = await MigrationRunner.RunAsync(parsedPlan.Value, options, agentRunner).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            Console.Error.WriteLine($"APPLY BLOCKED/FAILED [{result.Error.Code}]: {result.Error.Message}");
            return 1;
        }

        var run = result.Value;
        Console.WriteLine($"SUCCESS: MigrationPlan '{run.VerifiedPlan.PlanId}' reached status '{run.VerifiedPlan.Status}'.");
        Console.WriteLine($"  Stage A Deterministic Ops : {run.StageA.AppliedOperations.Count}");
        Console.WriteLine($"  Stage B Obligations Run   : {run.StageB.ExecutedObligations.Count}");
        Console.WriteLine($"  Guardrails Emitted        : {run.Guardrails.RulesJsonPath}, {run.Guardrails.NetArchTestPath}");
        Console.WriteLine($"  Post-Condition Verify     : Conformant={run.PostConditionReport.IsConformant} (Errors={run.PostConditionReport.ErrorCount.Value}, Warnings={run.PostConditionReport.WarningCount.Value})");
        return 0;
    }
}
