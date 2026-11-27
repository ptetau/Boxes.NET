using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Verifiable.Contracts;
using Boxes.Core.Domain;
using Boxes.Core.Engines;

namespace Boxes.Roslyn.Execution;

public sealed record DeterministicPassResult(
    ImmutableList<string> AppliedOperations,
    ImmutableList<string> CreatedFiles,
    ImmutableList<string> ModifiedFiles);

/// <summary>
/// Stage A — Deterministic Roslyn &amp; MSBuild Pass:
/// Executes RenameComponent, MoveComponentToContainer, AddRelationship,
/// InvertDependency port scaffolding, and ResolutionPromptPackage scaffoldContracts.
/// </summary>
public static class DeterministicRefactoringExecutor
{
    public static async Task<Result<DeterministicPassResult, ArchitectureError>> ExecuteAsync(
        MigrationPlan plan,
        string repoRoot,
        CancellationToken ct = default)
    {
        var appliedOps = ImmutableList.CreateBuilder<string>();
        var createdFiles = ImmutableList.CreateBuilder<string>();
        var modifiedFiles = ImmutableList.CreateBuilder<string>();

        var containerLookup = plan.TargetArchitecture.System.Containers
            .ToDictionary(c => c.Id, c => c);

        // 1. Execute deterministic DiffOperations.
        foreach (var op in plan.DeterministicOperations)
        {
            ct.ThrowIfCancellationRequested();

            switch (op.Kind)
            {
                case DiffOperationKind.RenameComponent:
                    if (!string.IsNullOrWhiteSpace(op.OldNamespace)
                        && !string.IsNullOrWhiteSpace(op.NewNamespace)
                        && !string.Equals(op.OldNamespace, op.NewNamespace, StringComparison.Ordinal))
                    {
                        var touched = await RewriteNamespaceAcrossRepoAsync(
                            repoRoot, op.OldNamespace!, op.NewNamespace!, ct).ConfigureAwait(false);
                        modifiedFiles.AddRange(touched);
                        appliedOps.Add($"{op.OperationId}: Renamed namespace '{op.OldNamespace}' -> '{op.NewNamespace}' ({touched.Count} files).");
                    }
                    else
                    {
                        appliedOps.Add($"{op.OperationId}: Renamed component metadata '{op.PrimaryComponentId.Value}'.");
                    }

                    break;

                case DiffOperationKind.MoveComponentToContainer:
                    if (op.SourceContainerId.HasValue
                        && op.TargetContainerId.HasValue
                        && containerLookup.TryGetValue(op.TargetContainerId.Value, out var targetContainer))
                    {
                        var oldNs = op.OldNamespace;
                        var newNs = op.NewNamespace ?? oldNs;

                        var moved = await MoveComponentFilesAsync(
                            repoRoot,
                            targetContainer.Mapping.ProjectPath.Value,
                            oldNs,
                            newNs,
                            ct).ConfigureAwait(false);

                        modifiedFiles.AddRange(moved);

                        if (!string.IsNullOrWhiteSpace(oldNs)
                            && !string.IsNullOrWhiteSpace(newNs)
                            && !string.Equals(oldNs, newNs, StringComparison.Ordinal))
                        {
                            var updatedUsings = await RewriteNamespaceAcrossRepoAsync(
                                repoRoot, oldNs!, newNs!, ct).ConfigureAwait(false);
                            modifiedFiles.AddRange(updatedUsings);
                        }

                        appliedOps.Add($"{op.OperationId}: Moved component '{op.PrimaryComponentId.Value}' into '{targetContainer.Id.Value}' ({moved.Count} files moved).");
                    }

                    break;

                case DiffOperationKind.AddRelationship:
                    if (op.SourceContainerId.HasValue
                        && op.TargetContainerId.HasValue
                        && op.SourceContainerId.Value != op.TargetContainerId.Value
                        && containerLookup.TryGetValue(op.SourceContainerId.Value, out var srcCnt)
                        && containerLookup.TryGetValue(op.TargetContainerId.Value, out var tgtCnt))
                    {
                        var changedProj = EnsureProjectReference(
                            repoRoot,
                            srcCnt.Mapping.ProjectPath.Value,
                            tgtCnt.Mapping.ProjectPath.Value);
                        if (changedProj is not null)
                        {
                            modifiedFiles.Add(changedProj);
                        }

                        appliedOps.Add($"{op.OperationId}: Ensured ProjectReference '{srcCnt.Mapping.AssemblyName.Value}' -> '{tgtCnt.Mapping.AssemblyName.Value}'.");
                    }
                    else
                    {
                        appliedOps.Add($"{op.OperationId}: Recorded intra-container relationship '{op.PrimaryComponentId.Value}' -> '{op.TargetComponentId?.Value}'.");
                    }

                    break;

                case DiffOperationKind.InvertDependency:
                    if (op.SourceContainerId.HasValue
                        && op.TargetContainerId.HasValue
                        && op.SourceContainerId.Value != op.TargetContainerId.Value
                        && containerLookup.TryGetValue(op.SourceContainerId.Value, out var invSrcCnt)
                        && containerLookup.TryGetValue(op.TargetContainerId.Value, out var invTgtCnt))
                    {
                        // Inverted edge B -> A means target container references source container.
                        var changedProj = EnsureProjectReference(
                            repoRoot,
                            invTgtCnt.Mapping.ProjectPath.Value,
                            invSrcCnt.Mapping.ProjectPath.Value);
                        if (changedProj is not null)
                        {
                            modifiedFiles.Add(changedProj);
                        }

                        appliedOps.Add($"{op.OperationId}: Prepared inverted ProjectReference '{invTgtCnt.Mapping.AssemblyName.Value}' -> '{invSrcCnt.Mapping.AssemblyName.Value}'.");
                    }

                    break;
            }
        }

        // 2. Scaffold contracts declared in ResolutionPromptPackages.
        foreach (var obl in plan.Obligations)
        {
            if (obl.ResolutionPrompt is not { } pkg)
            {
                continue;
            }

            foreach (var contract in pkg.ScaffoldContracts)
            {
                var created = await WriteScaffoldContractAsync(repoRoot, plan.TargetArchitecture, contract, ct)
                    .ConfigureAwait(false);
                if (created is not null)
                {
                    createdFiles.Add(created);
                    appliedOps.Add($"Scaffolded contract '{contract.Name}' ({contract.Kind}) in '{created}'.");
                }
            }
        }

        return Result<DeterministicPassResult, ArchitectureError>.Ok(
            new DeterministicPassResult(
                appliedOps.ToImmutable(),
                createdFiles.Distinct(StringComparer.Ordinal).ToImmutableList(),
                modifiedFiles.Distinct(StringComparer.Ordinal).ToImmutableList()));
    }

    /// <summary>
    /// Rewrites matching namespace declarations and using directives across all .cs files in the repository
    /// using Roslyn's CSharpSyntaxRewriter.
    /// </summary>
    public static async Task<List<string>> RewriteNamespaceAcrossRepoAsync(
        string repoRoot,
        string oldNamespace,
        string newNamespace,
        CancellationToken ct = default)
    {
        var modified = new List<string>();
        var csFiles = Directory.EnumerateFiles(repoRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !IsIgnoredBuildPath(p))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var rewriter = new NamespaceSyntaxRewriter(oldNamespace, newNamespace);

        foreach (var file in csFiles)
        {
            ct.ThrowIfCancellationRequested();
            var original = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var tree = CSharpSyntaxTree.ParseText(original, cancellationToken: ct);
            var root = await tree.GetRootAsync(ct).ConfigureAwait(false);
            var updatedRoot = rewriter.Visit(root);
            var updated = updatedRoot.ToFullString();

            if (!string.Equals(original, updated, StringComparison.Ordinal))
            {
                await File.WriteAllTextAsync(file, updated, ct).ConfigureAwait(false);
                modified.Add(Path.GetRelativePath(repoRoot, file).Replace('\\', '/'));
            }
        }

        return modified;
    }

    private static async Task<List<string>> MoveComponentFilesAsync(
        string repoRoot,
        string targetProjectRelPath,
        string? oldNamespace,
        string? newNamespace,
        CancellationToken ct)
    {
        var moved = new List<string>();
        if (string.IsNullOrWhiteSpace(oldNamespace))
        {
            return moved;
        }

        var targetProjFull = Path.GetFullPath(Path.Combine(repoRoot, targetProjectRelPath));
        var targetProjDir = Path.GetDirectoryName(targetProjFull);
        if (string.IsNullOrWhiteSpace(targetProjDir))
        {
            return moved;
        }

        var subFolderName = (newNamespace ?? oldNamespace)!.Split('.').Last();
        var destDir = Path.Combine(targetProjDir, subFolderName);

        var csFiles = Directory.EnumerateFiles(repoRoot, "*.cs", SearchOption.AllDirectories)
            .Where(p => !IsIgnoredBuildPath(p))
            .ToList();

        foreach (var file in csFiles)
        {
            var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var tree = CSharpSyntaxTree.ParseText(text, cancellationToken: ct);
            var root = await tree.GetRootAsync(ct).ConfigureAwait(false);

            var declaresOldNs = root.DescendantNodes()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .Any(ns => SymbolResolver.NamespaceMatchesPrefix(ns.Name.ToString(), oldNamespace));

            if (!declaresOldNs)
            {
                continue;
            }

            if (Path.GetFullPath(file).StartsWith(targetProjDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(destDir);
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(destFile))
            {
                File.Delete(destFile);
            }

            File.Move(file, destFile);
            moved.Add(Path.GetRelativePath(repoRoot, destFile).Replace('\\', '/'));
        }

        return moved;
    }

    /// <summary>
    /// Idempotently adds a &lt;ProjectReference Include="..." /&gt; element into <paramref name="sourceProjectRelPath"/>.
    /// </summary>
    public static string? EnsureProjectReference(
        string repoRoot,
        string sourceProjectRelPath,
        string targetProjectRelPath)
    {
        var srcFull = Path.GetFullPath(Path.Combine(repoRoot, sourceProjectRelPath));
        var tgtFull = Path.GetFullPath(Path.Combine(repoRoot, targetProjectRelPath));
        if (!File.Exists(srcFull) || !File.Exists(tgtFull) || string.Equals(srcFull, tgtFull, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var srcDir = Path.GetDirectoryName(srcFull)!;
        var relRef = Path.GetRelativePath(srcDir, tgtFull).Replace('/', '\\');

        var doc = XDocument.Load(srcFull);
        var root = doc.Root;
        if (root is null)
        {
            return null;
        }

        var existingRefs = root.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => v is not null)
            .ToList();

        if (existingRefs.Any(v =>
                string.Equals(v!.Replace('\\', '/'), relRef.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var refGroup = root.Elements("ItemGroup")
            .FirstOrDefault(g => g.Elements("ProjectReference").Any());

        if (refGroup is null)
        {
            refGroup = new XElement("ItemGroup");
            root.Add(refGroup);
        }

        refGroup.Add(new XElement("ProjectReference", new XAttribute("Include", relRef)));
        doc.Save(srcFull);
        return Path.GetRelativePath(repoRoot, srcFull).Replace('\\', '/');
    }

    private static async Task<string?> WriteScaffoldContractAsync(
        string repoRoot,
        C4Architecture targetArch,
        ScaffoldContract contract,
        CancellationToken ct)
    {
        var comp = ConformanceVerifier.FindComponent(targetArch, contract.TargetComponentId);
        var containerId = ConformanceVerifier.FindContainingContainer(targetArch, contract.TargetComponentId);
        if (!comp.HasValue || !containerId.HasValue)
        {
            return null;
        }

        var container = targetArch.System.Containers.FirstOrDefault(c => c.Id == containerId.Value);
        var projFull = Path.GetFullPath(Path.Combine(repoRoot, container.Mapping.ProjectPath.Value));
        var projDir = Path.GetDirectoryName(projFull);
        if (string.IsNullOrWhiteSpace(projDir))
        {
            return null;
        }

        var ns = comp.Value.Mapping.RootNamespaces.Count > 0
            ? comp.Value.Mapping.RootNamespaces[0].Value
            : container.Mapping.AssemblyName.Value;

        var contractsDir = Path.Combine(projDir, "Contracts");
        Directory.CreateDirectory(contractsDir);

        var filePath = Path.Combine(contractsDir, $"{contract.Name}.cs");
        var code = $"""
            // <auto-generated>
            // Scaffolded by Boxes.NET Stage A Deterministic Pass for component '{contract.TargetComponentId.Value}'.
            // </auto-generated>
            using System;

            namespace {ns};

            {contract.Definition}
            """;

        await File.WriteAllTextAsync(filePath, code + Environment.NewLine, ct).ConfigureAwait(false);
        return Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');
    }

    private static bool IsIgnoredBuildPath(string path)
    {
        var norm = path.Replace('\\', '/');
        return norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
               || norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
               || norm.Contains("/.git/", StringComparison.OrdinalIgnoreCase)
               || norm.Contains("/.c4engine/", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class NamespaceSyntaxRewriter(string oldNamespace, string newNamespace) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            var visited = (NamespaceDeclarationSyntax)base.VisitNamespaceDeclaration(node)!;
            var rewritten = RewriteName(visited.Name);
            return rewritten is not null ? visited.WithName(rewritten.WithTriviaFrom(visited.Name)) : visited;
        }

        public override SyntaxNode? VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            var visited = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;
            var rewritten = RewriteName(visited.Name);
            return rewritten is not null ? visited.WithName(rewritten.WithTriviaFrom(visited.Name)) : visited;
        }

        public override SyntaxNode? VisitUsingDirective(UsingDirectiveSyntax node)
        {
            var visited = (UsingDirectiveSyntax)base.VisitUsingDirective(node)!;
            if (visited.Name is not null)
            {
                var rewritten = RewriteName(visited.Name);
                if (rewritten is not null)
                {
                    return visited.WithName(rewritten.WithTriviaFrom(visited.Name));
                }
            }

            return visited;
        }

        private NameSyntax? RewriteName(NameSyntax name)
        {
            var text = name.ToString();
            if (string.Equals(text, oldNamespace, StringComparison.Ordinal))
            {
                return SyntaxFactory.ParseName(newNamespace);
            }

            if (text.StartsWith(oldNamespace + ".", StringComparison.Ordinal))
            {
                var suffix = text[oldNamespace.Length..];
                return SyntaxFactory.ParseName(newNamespace + suffix);
            }

            return null;
        }
    }
}
