using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;

namespace Boxes.Roslyn.Planning;

/// <summary>
/// Extracts a Minimal AST Context Slice for each UnresolvedObligation (Section 3.3):
/// caller method body, target symbol signature, input/output types, and SemanticModel dataflow reads/writes.
/// </summary>
public static class AstContextSlicer
{
    public static async Task<MigrationPlan> EnrichPlanWithSlicesAsync(
        MigrationPlan plan,
        string solutionOrProjectPath,
        CancellationToken ct = default)
    {
        if (plan.Obligations.Count == 0 || string.IsNullOrWhiteSpace(solutionOrProjectPath))
        {
            return plan;
        }

        SolutionExtractor.EnsureMSBuildRegistered();
        var fullPath = Path.GetFullPath(solutionOrProjectPath);
        var rootDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();

        using var workspace = MSBuildWorkspace.Create();
        var solution = fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? (await workspace.OpenProjectAsync(fullPath, cancellationToken: ct).ConfigureAwait(false)).Solution
            : await workspace.OpenSolutionAsync(fullPath, cancellationToken: ct).ConfigureAwait(false);

        return await EnrichPlanWithSlicesAsync(plan, solution, rootDir, ct).ConfigureAwait(false);
    }

    public static async Task<MigrationPlan> EnrichPlanWithSlicesAsync(
        MigrationPlan plan,
        Solution solution,
        string rootDirectory,
        CancellationToken ct = default)
    {
        var current = plan;
        foreach (var obligation in plan.Obligations)
        {
            if (obligation.ViolationSites.Count == 0)
            {
                continue;
            }

            AstContextSlice? bestSlice = null;
            foreach (var site in obligation.ViolationSites)
            {
                var candidate = await ExtractSliceForSiteAsync(solution, rootDirectory, site, ct)
                    .ConfigureAwait(false);
                if (!candidate.HasValue)
                {
                    continue;
                }

                bestSlice ??= candidate;
                if (candidate.Value.InputOutputTypes.Count > 0)
                {
                    bestSlice = candidate;
                    break;
                }
            }

            if (bestSlice.HasValue)
            {
                var attached = MigrationPlanner.AttachContextSlice(current, obligation.Id, bestSlice.Value);
                if (attached.IsSuccess)
                {
                    current = attached.Value;
                }
            }
        }

        return current;
    }

    public static async Task<AstContextSlice?> ExtractSliceForSiteAsync(
        Solution solution,
        string rootDirectory,
        ViolationSite site,
        CancellationToken ct = default)
    {
        var normalizedTarget = site.FilePath.Replace('\\', '/');
        Document? doc = solution.Projects
            .SelectMany(p => p.Documents)
            .FirstOrDefault(d =>
            {
                if (string.IsNullOrWhiteSpace(d.FilePath)) return false;
                var rel = Path.GetRelativePath(rootDirectory, d.FilePath).Replace('\\', '/');
                return string.Equals(rel, normalizedTarget, StringComparison.OrdinalIgnoreCase)
                    || d.FilePath.Replace('\\', '/').EndsWith("/" + normalizedTarget, StringComparison.OrdinalIgnoreCase);
            });

        if (doc is null)
        {
            return null;
        }

        var root = await doc.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await doc.GetSemanticModelAsync(ct).ConfigureAwait(false);
        var text = await doc.GetTextAsync(ct).ConfigureAwait(false);
        if (root is null || model is null)
        {
            return null;
        }

        var lineIdx = Math.Clamp(site.Line.Value - 1, 0, Math.Max(0, text.Lines.Count - 1));
        var lineSpan = text.Lines[lineIdx].Span;
        var token = root.FindToken(lineSpan.Start);
        var node = token.Parent;

        var enclosingMethod = node?.AncestorsAndSelf().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
        var methodBody = enclosingMethod?.ToFullString().Trim() ?? site.Snippet;

        var ioTypes = ImmutableList.CreateBuilder<string>();
        var reads = ImmutableList.CreateBuilder<string>();
        var writes = ImmutableList.CreateBuilder<string>();
        string targetSignature = site.TargetSymbol;

        if (enclosingMethod is not null && model.GetDeclaredSymbol(enclosingMethod, ct) is IMethodSymbol callerSym)
        {
            if (callerSym.ReturnType.SpecialType != SpecialType.System_Void)
            {
                ioTypes.Add("return: " + callerSym.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }

            foreach (var p in callerSym.Parameters)
            {
                ioTypes.Add($"{p.Name}: {p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}");
            }

            // DataFlow analysis on caller method body.
            DataFlowAnalysis? df = null;
            if (enclosingMethod.Body is not null)
            {
                df = model.AnalyzeDataFlow(enclosingMethod.Body);
            }
            else if (enclosingMethod.ExpressionBody is not null)
            {
                df = model.AnalyzeDataFlow(enclosingMethod.ExpressionBody.Expression);
            }

            if (df is { Succeeded: true })
            {
                foreach (var r in df.ReadInside.Select(s => s.Name).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
                {
                    reads.Add(r);
                }

                foreach (var w in df.WrittenInside.Select(s => s.Name).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
                {
                    writes.Add(w);
                }
            }
        }

        // Resolve exact target symbol signature on the violating line if possible.
        var lineNode = root.DescendantNodes(lineSpan)
            .FirstOrDefault(n => n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or IdentifierNameSyntax);
        if (lineNode is not null)
        {
            var symInfo = model.GetSymbolInfo(lineNode, ct);
            var resolved = symInfo.Symbol ?? symInfo.CandidateSymbols.FirstOrDefault();
            if (resolved is not null)
            {
                targetSignature = resolved.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            }
        }

        return new AstContextSlice(
            methodBody,
            targetSignature,
            ioTypes.ToImmutable(),
            reads.ToImmutable(),
            writes.ToImmutable());
    }
}
