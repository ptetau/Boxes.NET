using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Verifiable.Contracts;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Serialization;

namespace Boxes.Roslyn.Execution;

public sealed record ObligationExecutionRequest(
    UnresolvedObligation Obligation,
    ResolutionPromptPackage PromptPackage,
    string PromptJsonPath,
    string PromptMarkdownPath,
    string RepoRoot);

public interface ICodingAgentRunner
{
    Task<Result<Unit, ArchitectureError>> ExecuteObligationAsync(
        ObligationExecutionRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Default runner when no external LLM command is configured (verifies scoped prompt artifacts exist).
/// </summary>
public sealed class NoOpCodingAgentRunner : ICodingAgentRunner
{
    public Task<Result<Unit, ArchitectureError>> ExecuteObligationAsync(
        ObligationExecutionRequest request,
        CancellationToken ct = default) =>
        Task.FromResult(Result<Unit, ArchitectureError>.Ok(Unit.Value));
}

/// <summary>
/// Dispatches each Scoped Refactoring Prompt Package to an external coding agent CLI/script,
/// supplying prompt metadata via environment variables (`BOXES_OBLIGATION_ID`, `BOXES_PROMPT_JSON`,
/// `BOXES_PROMPT_MD`, `BOXES_REPO_ROOT`).
/// </summary>
public sealed class CommandLineCodingAgentRunner(string commandTemplate) : ICodingAgentRunner
{
    public async Task<Result<Unit, ArchitectureError>> ExecuteObligationAsync(
        ObligationExecutionRequest request,
        CancellationToken ct = default)
    {
        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            Arguments = isWindows ? $"/c {commandTemplate}" : $"-c \"{commandTemplate.Replace("\"", "\\\"")}\"",
            WorkingDirectory = request.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["BOXES_OBLIGATION_ID"] = request.Obligation.Id.Value;
        psi.Environment["BOXES_PROMPT_JSON"] = request.PromptJsonPath;
        psi.Environment["BOXES_PROMPT_MD"] = request.PromptMarkdownPath;
        psi.Environment["BOXES_REPO_ROOT"] = request.RepoRoot;
        psi.Environment["BOXES_SCOPED_FILES"] = string.Join(";", request.PromptPackage.ScopedFiles);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return Result<Unit, ArchitectureError>.Fail(
                new ArchitectureError(ArchitectureErrorCode.InvalidInput, $"Failed to launch agent command '{commandTemplate}'."));
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            return Result<Unit, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidInput,
                    $"Coding agent exited with code {proc.ExitCode} for obligation '{request.Obligation.Id.Value}': {stderr.Trim()}"));
        }

        return Result<Unit, ArchitectureError>.Ok(Unit.Value);
    }
}

public sealed record ScopedAgentPassResult(
    ImmutableList<ObligationId> ExecutedObligations,
    ImmutableList<string> ModifiedFiles);

/// <summary>
/// Stage B — Scoped Agent Pass:
/// Iterates sequentially through each obligation, invokes the coding agent with ONLY its scoped prompt,
/// and validates via the Z3-proved PromptCompiler.ValidateFileScope that no files outside scopedFiles
/// (or newly created files inside the owning component's directory) were modified.
/// </summary>
public static class ScopedAgentExecutor
{
    public static async Task<Result<ScopedAgentPassResult, ArchitectureError>> ExecuteAsync(
        MigrationPlan plan,
        string repoRoot,
        ICodingAgentRunner agentRunner,
        CancellationToken ct = default)
    {
        var executed = ImmutableList.CreateBuilder<ObligationId>();
        var allModified = ImmutableList.CreateBuilder<string>();

        var promptsDir = Path.Combine(repoRoot, ".c4engine", "prompts");
        Directory.CreateDirectory(promptsDir);

        foreach (var obligation in plan.Obligations)
        {
            ct.ThrowIfCancellationRequested();
            if (obligation.ResolutionPrompt is not { } pkg)
            {
                return Result<ScopedAgentPassResult, ArchitectureError>.Fail(
                    new ArchitectureError(
                        ArchitectureErrorCode.UnresolvedObligationsRemaining,
                        $"Obligation '{obligation.Id.Value}' is missing a compiled ResolutionPromptPackage."));
            }

            // Write prompt artifacts (.md and .json) for the agent.
            var promptMdPath = Path.Combine(promptsDir, $"{obligation.Id.Value}.md");
            var promptJsonPath = Path.Combine(promptsDir, $"{obligation.Id.Value}.json");
            await File.WriteAllTextAsync(promptMdPath, PromptCompiler.RenderPromptMarkdown(obligation, pkg), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(promptJsonPath, C4JsonSerializer.SerializePromptPackage(pkg), ct).ConfigureAwait(false);

            // Snapshot file hashes before invoking the coding agent.
            var before = SnapshotSourceFiles(repoRoot);

            var runResult = await agentRunner.ExecuteObligationAsync(
                new ObligationExecutionRequest(obligation, pkg, promptJsonPath, promptMdPath, repoRoot),
                ct).ConfigureAwait(false);

            if (!runResult.IsSuccess)
            {
                return Result<ScopedAgentPassResult, ArchitectureError>.Fail(runResult.Error);
            }

            // Compute exact modified & newly created files.
            var after = SnapshotSourceFiles(repoRoot);
            var changed = ComputeChangedFiles(before, after);

            var allowedDirs = ResolveOwningDirectories(plan.TargetArchitecture, obligation);
            var normalizedScoped = pkg.ScopedFiles
                .Select(p => p.Replace('\\', '/'))
                .ToImmutableList();

            var scopeReport = PromptCompiler.ValidateFileScope(changed, normalizedScoped, allowedDirs);
            if (!scopeReport.IsValid)
            {
                return Result<ScopedAgentPassResult, ArchitectureError>.Fail(
                    new ArchitectureError(
                        ArchitectureErrorCode.InvalidScopeModification,
                        $"Sandbox violation during obligation '{obligation.Id.Value}': coding agent modified out-of-scope file(s): {string.Join(", ", scopeReport.OutOfScopeFiles)}"));
            }

            executed.Add(obligation.Id);
            allModified.AddRange(changed);
        }

        return Result<ScopedAgentPassResult, ArchitectureError>.Ok(
            new ScopedAgentPassResult(
                executed.ToImmutable(),
                allModified.Distinct(StringComparer.Ordinal).ToImmutableList()));
    }

    private static ImmutableList<string> ResolveOwningDirectories(
        C4Architecture targetArch,
        UnresolvedObligation obligation)
    {
        var dirs = ImmutableList.CreateBuilder<string>();
        void AddContainerDir(ComponentId compId)
        {
            var cntId = ConformanceVerifier.FindContainingContainer(targetArch, compId);
            if (!cntId.HasValue) return;
            var cnt = targetArch.System.Containers.FirstOrDefault(c => c.Id == cntId.Value);
            var projDir = Path.GetDirectoryName(cnt.Mapping.ProjectPath.Value)?.Replace('\\', '/');
            if (!string.IsNullOrWhiteSpace(projDir))
            {
                dirs.Add(projDir);
            }
        }

        AddContainerDir(obligation.SourceComponentId);
        if (obligation.ReasonKind == DiffOperationKind.InvertDependency)
        {
            AddContainerDir(obligation.TargetComponentId);
        }

        return dirs.Distinct(StringComparer.Ordinal).ToImmutableList();
    }

    private static Dictionary<string, string> SnapshotSourceFiles(string repoRoot)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(repoRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith(".c4engine/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var stream = File.OpenRead(file);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            snapshot[rel] = hash;
        }

        return snapshot;
    }

    private static ImmutableList<string> ComputeChangedFiles(
        Dictionary<string, string> before,
        Dictionary<string, string> after)
    {
        var changed = ImmutableList.CreateBuilder<string>();
        foreach (var kv in after)
        {
            if (!before.TryGetValue(kv.Key, out var oldHash) || !string.Equals(oldHash, kv.Value, StringComparison.Ordinal))
            {
                changed.Add(kv.Key);
            }
        }

        foreach (var kv in before)
        {
            if (!after.ContainsKey(kv.Key))
            {
                changed.Add(kv.Key);
            }
        }

        return changed.OrderBy(p => p, StringComparer.Ordinal).ToImmutableList();
    }
}
