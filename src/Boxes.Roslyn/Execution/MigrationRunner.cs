using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Verifiable.Contracts;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Roslyn.Execution;

public sealed record MigrationRunOptions(
    string SolutionOrProjectPath,
    string RepoRoot,
    bool CreateGitCheckpoint = false,
    bool RunDotnetTest = false);

public sealed record MigrationRunResult(
    MigrationPlan VerifiedPlan,
    DeterministicPassResult StageA,
    ScopedAgentPassResult StageB,
    GeneratedGuardrailPaths Guardrails,
    VerificationReport PostConditionReport);

/// <summary>
/// Engine 4 Orchestrator: Runs Stage A -> Stage B -> Stage C under the Verifiable.NET
/// [MustConsume] PendingVerificationGate linear obligation token so post-condition
/// verification can never be silently bypassed.
/// </summary>
public static class MigrationRunner
{
    public static async Task<Result<MigrationRunResult, ArchitectureError>> RunAsync(
        MigrationPlan plan,
        MigrationRunOptions options,
        ICodingAgentRunner agentRunner,
        CancellationToken ct = default)
    {
        // Gate check: blocks disk mutation unless plan is ReadyToExecute with zero unresolved obligations.
        var gateResult = MigrationPlanner.BeginExecution(plan);
        if (!gateResult.IsSuccess)
        {
            return Result<MigrationRunResult, ArchitectureError>.Fail(gateResult.Error);
        }

        var gate = gateResult.Value;

        // Stage A — Deterministic Roslyn/MSBuild Pass
        var stageAResult = await DeterministicRefactoringExecutor.ExecuteAsync(plan, options.RepoRoot, ct)
            .ConfigureAwait(false);
        if (!stageAResult.IsSuccess)
        {
            Obligation.Discard(gate, "Stage A deterministic refactoring failed before verification.");
            return Result<MigrationRunResult, ArchitectureError>.Fail(stageAResult.Error);
        }

        if (options.CreateGitCheckpoint)
        {
            TryCreateGitCheckpoint(options.RepoRoot, "chore(arch): apply deterministic C4 structural moves");
        }

        // Stage B — Scoped Agent Pass with strict file-scope sandbox check
        var stageBResult = await ScopedAgentExecutor.ExecuteAsync(plan, options.RepoRoot, agentRunner, ct)
            .ConfigureAwait(false);
        if (!stageBResult.IsSuccess)
        {
            Obligation.Discard(gate, "Stage B scoped agent execution failed or violated file sandbox.");
            return Result<MigrationRunResult, ArchitectureError>.Fail(stageBResult.Error);
        }

        // Stage C — Guardrail Compilation & Post-Condition Verification Gate
        var guardrails = await GuardrailGenerator.GenerateAsync(plan.TargetArchitecture, options.RepoRoot, ct)
            .ConfigureAwait(false);

        var postExtract = await SolutionExtractor.ExtractFromPathAsync(
            options.SolutionOrProjectPath,
            baseline: plan.TargetArchitecture,
            gitRepoPath: options.RepoRoot,
            ct: ct).ConfigureAwait(false);

        var postReport = postExtract.BaselineVerification
            ?? ConformanceVerifier.VerifyReferences(
                plan.TargetArchitecture,
                postExtract.ObservedReferences,
                SymbolResolver.DefaultForbiddenInfraPrefixes());

        if (options.RunDotnetTest && postReport.IsConformant)
        {
            var testExit = RunDotnetTest(options.SolutionOrProjectPath);
            if (testExit != 0)
            {
                Obligation.Discard(gate, $"Post-condition dotnet test failed with exit code {testExit}.");
                return Result<MigrationRunResult, ArchitectureError>.Fail(
                    new ArchitectureError(
                        ArchitectureErrorCode.InvalidStateTransition,
                        $"Post-condition `dotnet test` failed with exit code {testExit}."));
            }
        }

        // Consume linear verification gate token ([ConsumesObligation]).
        var verifiedResult = MigrationPlanner.CompleteVerification(plan, gate, postReport);
        if (!verifiedResult.IsSuccess)
        {
            return Result<MigrationRunResult, ArchitectureError>.Fail(verifiedResult.Error);
        }

        // Persist Verified migration-plan.json.
        var planPath = Path.Combine(options.RepoRoot, ".c4engine", "migration-plan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(
            planPath,
            C4JsonSerializer.SerializeMigrationPlan(verifiedResult.Value),
            ct).ConfigureAwait(false);

        return Result<MigrationRunResult, ArchitectureError>.Ok(
            new MigrationRunResult(
                verifiedResult.Value,
                stageAResult.Value,
                stageBResult.Value,
                guardrails,
                postReport));
    }

    private static void TryCreateGitCheckpoint(string repoRoot, string commitMessage)
    {
        try
        {
            RunProcess("git", "add -A", repoRoot);
            RunProcess("git", $"commit -m \"{commitMessage}\"", repoRoot);
        }
        catch
        {
            // Non-git workspace or nothing to commit.
        }
    }

    private static int RunDotnetTest(string solutionOrProjectPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(solutionOrProjectPath)) ?? Directory.GetCurrentDirectory();
        return RunProcess("dotnet", $"test \"{solutionOrProjectPath}\" --nologo", dir);
    }

    private static int RunProcess(string fileName, string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc is null) return -1;
        proc.WaitForExit(120_000);
        return proc.ExitCode;
    }
}
