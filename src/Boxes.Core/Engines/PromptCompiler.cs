using System;
using System.Collections.Immutable;
using System.Text;
using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public readonly record struct PatternSuggestion(
    DecouplingPattern Pattern,
    string Rationale,
    string SuggestedContractTemplate);

public static class PromptCompiler
{
    /// <summary>
    /// Suggests concrete architectural decoupling patterns for an UnresolvedObligation
    /// based on its reason (InvertDependency vs SeverRelationship) and highest observed connascence.
    /// </summary>
    public static ImmutableList<PatternSuggestion> SuggestDecouplingPatterns(UnresolvedObligation obligation)
    {
        if (obligation.ReasonKind == DiffOperationKind.InvertDependency)
        {
            return ImmutableList.Create(
                new PatternSuggestion(
                    DecouplingPattern.PortAndAdapter,
                    "Dependency is being inverted: define an I<Service>Port interface inside the source component and implement it as an adapter in the target component.",
                    "public interface I<Service>Port { /* narrow domain contract */ }"),
                new PatternSuggestion(
                    DecouplingPattern.AntiCorruptionLayer,
                    "Translate target models through a dedicated adapter/mapper so domain contracts stay clean.",
                    "public sealed record <Domain>Contract(/* explicit domain fields */);"));
        }

        return ImmutableList.Create(
            new PatternSuggestion(
                DecouplingPattern.EventDrivenLocalProjection,
                "Replace synchronous cross-component queries with domain events and a local read-model snapshot store.",
                "public sealed record <Entity>ChangedEvent(Guid Id, DateTimeOffset OccurredAt);"),
            new PatternSuggestion(
                DecouplingPattern.PortAndAdapter,
                "Introduce a narrow Port interface in a shared contracts component or the calling component.",
                "public interface I<Capability>Port { /* minimal query/command */ }"),
            new PatternSuggestion(
                DecouplingPattern.PrimitiveParameterPassing,
                "Pass already-resolved scalar values or value objects from the orchestrating caller instead of querying the target component.",
                "// Pass required values directly as method parameters"),
            new PatternSuggestion(
                DecouplingPattern.AntiCorruptionLayer,
                "Isolate foreign types behind a dedicated Anti-Corruption Layer boundary.",
                "public sealed record <Boundary>Dto(/* explicit boundary values */);"));
    }

    /// <summary>
    /// Compiles a deterministic Scoped Refactoring Prompt Package bound to an obligation ID.
    /// Automatically derives scopedFiles from violationSites when not explicitly overridden.
    /// </summary>
    public static Result<ResolutionPromptPackage, ArchitectureError> CompilePromptPackage(
        UnresolvedObligation obligation,
        DecouplingPattern pattern,
        ImmutableList<ScaffoldContract> scaffoldContracts,
        ImmutableList<string> explicitScopedFiles,
        ImmutableList<string> forbiddenNamespaces,
        string executionPrompt)
    {
        if (string.IsNullOrWhiteSpace(executionPrompt))
        {
            return Result<ResolutionPromptPackage, ArchitectureError>.Fail(
                new ArchitectureError(
                    ArchitectureErrorCode.InvalidInput,
                    "Execution prompt text must be non-empty when compiling a ResolutionPromptPackage."));
        }

        var scopedFiles = explicitScopedFiles.Count > 0
            ? explicitScopedFiles
            : ExtractDistinctFiles(obligation.ViolationSites);

        return Result<ResolutionPromptPackage, ArchitectureError>.Ok(
            new ResolutionPromptPackage(
                obligation.Id,
                pattern,
                scaffoldContracts,
                scopedFiles,
                forbiddenNamespaces,
                executionPrompt));
    }

    /// <summary>
    /// Formally verified file-scope sandbox check run after Stage B agent execution:
    /// verifies every modified file is either explicitly in scopedFiles or resides inside
    /// an allowed owning component directory.
    /// </summary>
    public static ScopeValidationReport ValidateFileScope(
        ImmutableList<string> modifiedFiles,
        ImmutableList<string> scopedFiles,
        ImmutableList<string> allowedOwningDirectories)
    {
        Spec.Ensures<ScopeValidationReport>(
            result => result.IsValid == (result.OutOfScopeFiles.Count == 0),
            "Sandbox validation passes if and only if every modified file is within permitted scope.");

        var outOfScope = ImmutableList<string>.Empty;
        var i = 0;
        while (i < modifiedFiles.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= modifiedFiles.Count, "Modified file scan index stays in bounds.");
            Spec.Decreases(modifiedFiles.Count - i, "Remaining modified files shrink by one.");

            var file = modifiedFiles[i];
            bool allowed = ContainsExactPath(scopedFiles, file)
                           || MatchesAnyDirectoryPrefix(file, allowedOwningDirectories);
            if (!allowed)
            {
                outOfScope = outOfScope.Add(file);
            }

            i = i + 1;
        }

        return new ScopeValidationReport(outOfScope.Count == 0, outOfScope);
    }

    private static ImmutableList<string> ExtractDistinctFiles(ImmutableList<ViolationSite> sites)
    {
        var files = ImmutableList<string>.Empty;
        var i = 0;
        while (i < sites.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= sites.Count, "Violation site file scan stays in bounds.");
            Spec.Decreases(sites.Count - i, "Remaining sites shrink by one.");

            var path = sites[i].FilePath;
            if (!ContainsExactPath(files, path))
            {
                files = files.Add(path);
            }

            i = i + 1;
        }

        return files;
    }

    private static bool ContainsExactPath(ImmutableList<string> paths, string? target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        var i = 0;
        while (i < paths.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= paths.Count, "Path search stays in bounds.");
            Spec.Decreases(paths.Count - i, "Remaining paths shrink by one.");

            if (paths[i] == target)
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    private static bool MatchesAnyDirectoryPrefix(string? filePath, ImmutableList<string> directories)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return false;
        }

        var i = 0;
        while (i < directories.Count)
        {
            Spec.LoopInvariant(i >= 0 && i <= directories.Count, "Directory prefix scan stays in bounds.");
            Spec.Decreases(directories.Count - i, "Remaining directories shrink by one.");

            var dir = directories[i];
            if (!string.IsNullOrEmpty(dir)
                && (filePath == dir || filePath.StartsWith(dir + "/", StringComparison.Ordinal)))
            {
                return true;
            }

            i = i + 1;
        }

        return false;
    }

    /// <summary>
    /// Pure deterministic Markdown renderer for `.c4engine/prompts/obl-xxx.md` artifacts.
    /// </summary>
    [Unverifiable]
    public static string RenderPromptMarkdown(UnresolvedObligation obligation, ResolutionPromptPackage pkg)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Scoped Refactoring Prompt: `{pkg.ObligationId.Value}`");
        sb.AppendLine();
        sb.AppendLine($"- **Edge**: `{obligation.SourceComponentId.Value}` -> `{obligation.TargetComponentId.Value}` ({obligation.ReasonKind})");
        sb.AppendLine($"- **Pattern**: `{pkg.Pattern}`");
        sb.AppendLine();
        sb.AppendLine("## Execution Instructions");
        sb.AppendLine();
        sb.AppendLine(pkg.ExecutionPrompt);
        sb.AppendLine();
        sb.AppendLine("## Scoped Files (Strict Sandbox)");
        sb.AppendLine();
        foreach (var file in pkg.ScopedFiles)
        {
            sb.AppendLine($"- `{file}`");
        }

        if (pkg.ForbiddenNamespaces.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Forbidden Namespaces");
            sb.AppendLine();
            foreach (var ns in pkg.ForbiddenNamespaces)
            {
                sb.AppendLine($"- `{ns}`");
            }
        }

        if (pkg.ScaffoldContracts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Scaffolded Contracts");
            sb.AppendLine();
            foreach (var contract in pkg.ScaffoldContracts)
            {
                sb.AppendLine($"### `{contract.Name}` (`{contract.Kind}` in `{contract.TargetComponentId.Value}`)");
                sb.AppendLine("```csharp");
                sb.AppendLine(contract.Definition);
                sb.AppendLine("```");
            }
        }

        if (obligation.ViolationSites.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Violation Call Sites");
            sb.AppendLine();
            foreach (var site in obligation.ViolationSites)
            {
                sb.AppendLine($"- `{site.FilePath}:{site.Line.Value}` — `{site.CallerSymbol}` references `{site.TargetSymbol}` ({site.TargetSymbolKind}, connascence: `{site.Connascence}`)");
            }
        }

        if (obligation.ContextSlice.HasValue)
        {
            var slice = obligation.ContextSlice.Value;
            sb.AppendLine();
            sb.AppendLine("## Minimal AST Context Slice");
            sb.AppendLine();
            sb.AppendLine($"- **Target Signature**: `{slice.TargetSymbolSignature}`");
            if (slice.InputOutputTypes.Count > 0)
            {
                sb.AppendLine($"- **I/O Types**: {string.Join(", ", slice.InputOutputTypes)}");
            }

            if (slice.DataFlowReads.Count > 0)
            {
                sb.AppendLine($"- **DataFlow Reads**: {string.Join(", ", slice.DataFlowReads)}");
            }

            if (slice.DataFlowWrites.Count > 0)
            {
                sb.AppendLine($"- **DataFlow Writes**: {string.Join(", ", slice.DataFlowWrites)}");
            }

            sb.AppendLine();
            sb.AppendLine("```csharp");
            sb.AppendLine(slice.CallerMethodBody);
            sb.AppendLine("```");
        }

        return sb.ToString();
    }
}
