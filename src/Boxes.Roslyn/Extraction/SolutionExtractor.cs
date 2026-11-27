using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Operations;
using Boxes.Core.Domain;
using Boxes.Core.Engines;

namespace Boxes.Roslyn.Extraction;

public sealed record ExtractionOutput(
    C4Architecture DerivedArchitecture,
    ImmutableList<ObservedReference> ObservedReferences,
    ImmutableList<CouplingMetrics> CouplingMetrics,
    ImmutableList<ArchitecturalSmell> Smells,
    VerificationReport? BaselineVerification,
    ImmutableList<string> UnmappedSymbolDiagnostics);

/// <summary>
/// Engine 1: Deterministic Extractor &amp; Telemetry Profiler.
/// Opens a .sln or .csproj via MSBuildWorkspace, compiles all projects concurrently,
/// walks every SyntaxTree with SemanticModel + IOperation to capture cross-component references,
/// classifies Connascence, computes Martin's Instability, and overlays Git volatility.
/// </summary>
public static class SolutionExtractor
{
    private static readonly object LocatorLock = new();
    private static bool _msbuildRegistered;

    public static void EnsureMSBuildRegistered()
    {
        if (_msbuildRegistered || MSBuildLocator.IsRegistered)
        {
            _msbuildRegistered = true;
            return;
        }

        lock (LocatorLock)
        {
            if (_msbuildRegistered || MSBuildLocator.IsRegistered)
            {
                _msbuildRegistered = true;
                return;
            }

            MSBuildLocator.RegisterDefaults();
            _msbuildRegistered = true;
        }
    }

    public static async Task<ExtractionOutput> ExtractFromPathAsync(
        string solutionOrProjectPath,
        C4Architecture? baseline = null,
        string? gitRepoPath = null,
        int gitCommits = 100,
        CancellationToken ct = default)
    {
        EnsureMSBuildRegistered();

        var fullPath = Path.GetFullPath(solutionOrProjectPath);
        var rootDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var effectiveGitDir = gitRepoPath ?? FindGitRoot(rootDir);

        using var workspace = MSBuildWorkspace.Create();
        Solution solution = fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? (await workspace.OpenProjectAsync(fullPath, cancellationToken: ct).ConfigureAwait(false)).Solution
            : await workspace.OpenSolutionAsync(fullPath, cancellationToken: ct).ConfigureAwait(false);

        return await ExtractFromSolutionAsync(solution, rootDir, baseline, effectiveGitDir, gitCommits, ct)
            .ConfigureAwait(false);
    }

    public static async Task<ExtractionOutput> ExtractFromSolutionAsync(
        Solution solution,
        string rootDirectory,
        C4Architecture? baseline = null,
        string? gitRepoPath = null,
        int gitCommits = 100,
        CancellationToken ct = default)
    {
        var projects = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        // Compile all projects concurrently.
        var compilationTasks = projects.Select(async p => (Project: p, Compilation: await p.GetCompilationAsync(ct).ConfigureAwait(false)));
        var compiled = await Task.WhenAll(compilationTasks).ConfigureAwait(false);

        var observedBag = new ConcurrentBag<ObservedReference>();
        var discoveredTypesBag = new ConcurrentBag<DiscoveredTypeInfo>();

        // Walk every SyntaxTree across all compilations.
        Parallel.ForEach(compiled, entry =>
        {
            if (entry.Compilation is null)
            {
                return;
            }

            var assemblyName = entry.Compilation.AssemblyName ?? entry.Project.AssemblyName;
            foreach (var tree in entry.Compilation.SyntaxTrees)
            {
                var relPath = MakeRelativePath(rootDirectory, tree.FilePath);
                var semanticModel = entry.Compilation.GetSemanticModel(tree);
                var root = tree.GetRoot(ct);

                var walker = new ArchitecturalReferenceWalker(
                    semanticModel,
                    assemblyName,
                    relPath,
                    observedBag,
                    discoveredTypesBag);
                walker.Visit(root);
            }
        });

        var observedReferences = observedBag
            .OrderBy(r => r.FilePath, StringComparer.Ordinal)
            .ThenBy(r => r.Line.Value)
            .ThenBy(r => r.TargetSymbol, StringComparer.Ordinal)
            .ToImmutableList();

        var discoveredTypes = discoveredTypesBag
            .OrderBy(t => t.AssemblyName, StringComparer.Ordinal)
            .ThenBy(t => t.Namespace, StringComparer.Ordinal)
            .ThenBy(t => t.TypeName, StringComparer.Ordinal)
            .ToList();

        // Build base container/component topology from baseline if supplied, otherwise derive deterministically.
        var skeletonArch = baseline ?? DeriveArchitectureSkeleton(projects, discoveredTypes, rootDirectory);

        // Map relative files -> components for Git volatility overlay.
        var fileToComponent = new Dictionary<string, ComponentId>(StringComparer.OrdinalIgnoreCase);
        var unmappedDiagnostics = ImmutableList.CreateBuilder<string>();

        foreach (var dt in discoveredTypes)
        {
            var resolved = SymbolResolver.ResolveSymbol(skeletonArch, dt.AssemblyName, dt.Namespace, dt.MarkerAttribute);
            if (resolved.IsMapped && resolved.ComponentId.HasValue)
            {
                fileToComponent[GitVolatilityProfiler.NormalizeRelPath(dt.RelativeFilePath)] = resolved.ComponentId.Value;
            }
            else if (SymbolResolver.IsArchitecturalAssembly(skeletonArch, dt.AssemblyName))
            {
                unmappedDiagnostics.Add(
                    $"C4ERR001: Unmapped Architectural Symbol '{dt.TypeName}' in assembly '{dt.AssemblyName}' (namespace '{dt.Namespace}') at {dt.RelativeFilePath}:{dt.Line}.");
            }
        }

        var coChangeScores = GitVolatilityProfiler.ComputeCoChangeScores(gitRepoPath, fileToComponent, gitCommits);

        // Aggregate directed cross-component edges with callSiteCount, max ConnascenceLevel, and observed symbol kinds.
        var edgeAgg = new Dictionary<(ComponentId Source, ComponentId Target), EdgeAggregate>();

        foreach (var obs in observedReferences)
        {
            var srcRes = SymbolResolver.ResolveSymbol(skeletonArch, obs.EnclosingAssembly, obs.EnclosingNamespace, obs.EnclosingMarkerAttribute);
            var tgtRes = SymbolResolver.ResolveSymbol(skeletonArch, obs.TargetAssembly, obs.TargetNamespace, obs.TargetMarkerAttribute);

            if (!srcRes.IsMapped || !tgtRes.IsMapped)
            {
                continue;
            }

            var srcId = srcRes.ComponentId!.Value;
            var tgtId = tgtRes.ComponentId!.Value;
            if (srcId == tgtId)
            {
                continue;
            }

            var key = (srcId, tgtId);
            if (!edgeAgg.TryGetValue(key, out var agg))
            {
                agg = new EdgeAggregate();
                edgeAgg[key] = agg;
            }

            agg.CallSiteCount++;
            agg.MaxConnascence = TelemetryMath.MaxConnascence(agg.MaxConnascence, obs.Connascence);
            agg.ObservedKinds.Add(obs.TargetSymbolKind);
        }

        var relationships = ImmutableList.CreateBuilder<C4Relationship>();
        int relIndex = 0;
        foreach (var kv in edgeAgg
                     .OrderBy(e => e.Key.Source.Value, StringComparer.Ordinal)
                     .ThenBy(e => e.Key.Target.Value, StringComparer.Ordinal))
        {
            relIndex++;
            var (srcId, tgtId) = kv.Key;
            var agg = kv.Value;
            bool isBidirectional = edgeAgg.ContainsKey((tgtId, srcId));
            var coChange = coChangeScores.TryGetValue((srcId, tgtId), out var score)
                ? score
                : UnitInterval.From(0m);

            var baselineEdge = baseline.HasValue
                ? ConformanceVerifier.FindRelationship(baseline.Value.System.Relationships, srcId, tgtId)
                : null;

            var relId = baselineEdge?.Id ?? RelationshipId.From($"rel-{relIndex:D2}");
            var protocol = baselineEdge?.Protocol ?? "InProcess / Synchronous";
            var allowedKinds = baselineEdge is { AllowedSymbolKinds.Count: > 0 }
                ? baselineEdge.Value.AllowedSymbolKinds
                : agg.ObservedKinds.OrderBy(k => (int)k).ToImmutableList();

            relationships.Add(new C4Relationship(
                relId,
                srcId,
                tgtId,
                protocol,
                allowedKinds,
                new RelationshipTelemetry(
                    NonNegativeCount.From(Math.Min(agg.CallSiteCount, 10_000_000)),
                    agg.MaxConnascence,
                    isBidirectional,
                    coChange)));
        }

        var derivedArch = skeletonArch with
        {
            System = skeletonArch.System with
            {
                Relationships = relationships.ToImmutable()
            }
        };

        var couplingMetrics = SmellDetector.ComputeAllCouplingMetrics(derivedArch);
        var smells = SmellDetector.DetectSmells(derivedArch, UnitInterval.From(0.50m));
        VerificationReport? verificationReport = baseline.HasValue
            ? ConformanceVerifier.VerifyReferences(
                baseline.Value,
                observedReferences,
                SymbolResolver.DefaultForbiddenInfraPrefixes())
            : null;

        return new ExtractionOutput(
            derivedArch,
            observedReferences,
            couplingMetrics,
            smells,
            verificationReport,
            unmappedDiagnostics.ToImmutable());
    }

    private static C4Architecture DeriveArchitectureSkeleton(
        List<Project> projects,
        List<DiscoveredTypeInfo> discoveredTypes,
        string rootDirectory)
    {
        var containers = ImmutableList.CreateBuilder<C4Container>();
        var typesByAssembly = discoveredTypes
            .GroupBy(t => t.AssemblyName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var project in projects)
        {
            var asmName = project.AssemblyName;
            var containerSlug = Slugify("cnt", asmName);
            var relProjPath = string.IsNullOrWhiteSpace(project.FilePath)
                ? $"{project.Name}.csproj"
                : MakeRelativePath(rootDirectory, project.FilePath);

            var comps = ImmutableList.CreateBuilder<C4Component>();
            if (typesByAssembly.TryGetValue(asmName, out var asmTypes) && asmTypes.Count > 0)
            {
                // Group by explicit marker attribute if present, else by top-level component namespace.
                var grouped = asmTypes
                    .GroupBy(t => !string.IsNullOrWhiteSpace(t.MarkerAttribute)
                        ? "marker:" + t.MarkerAttribute
                        : "ns:" + InferComponentNamespace(asmName, t.Namespace),
                        StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal);

                foreach (var group in grouped)
                {
                    var sample = group.First();
                    bool isMarker = group.Key.StartsWith("marker:", StringComparison.Ordinal);
                    string rawKey = isMarker ? group.Key["marker:".Length..] : group.Key["ns:".Length..];
                    var compId = isMarker
                        ? ComponentId.From(rawKey)
                        : ComponentId.From(Slugify("cmp", rawKey));

                    var distinctNamespaces = group
                        .Select(t => string.IsNullOrWhiteSpace(t.Namespace) ? asmName : t.Namespace)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(n => n.Length)
                        .ThenBy(n => n, StringComparer.Ordinal)
                        .ToList();

                    var rootNamespaces = CollapseNamespaces(distinctNamespaces)
                        .Select(NamespacePrefix.From)
                        .ToImmutableList();

                    var displayName = DisplayName.From(rawKey.Contains('.') ? rawKey.Split('.').Last() : rawKey);
                    var stereotype = InferStereotype(asmName, rawKey);

                    comps.Add(new C4Component(
                        compId,
                        displayName,
                        stereotype,
                        new ComponentMapping(rootNamespaces, isMarker ? rawKey : null),
                        new ComponentRules(
                            AllowExternalInfra: stereotype != ComponentStereotype.DomainCore,
                            AllowedStereotypeTargets: ImmutableList<ComponentStereotype>.Empty)));
                }
            }
            else
            {
                comps.Add(new C4Component(
                    ComponentId.From(Slugify("cmp", asmName)),
                    DisplayName.From(project.Name),
                    InferStereotype(asmName, asmName),
                    new ComponentMapping(ImmutableList.Create(NamespacePrefix.From(asmName)), null),
                    new ComponentRules(true, ImmutableList<ComponentStereotype>.Empty)));
            }

            containers.Add(new C4Container(
                ContainerId.From(containerSlug),
                DisplayName.From(project.Name),
                ".NET 10 / C#",
                new ContainerMapping(AssemblyNameId.From(asmName), ProjectPath.From(relProjPath)),
                comps.ToImmutable()));
        }

        var systemName = Path.GetFileName(rootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(systemName))
        {
            systemName = "Target System";
        }

        return new C4Architecture(
            C4Architecture.DefaultSchemaUri,
            SchemaVersion.From("1.0.0"),
            new C4System(
                SystemId.From(Slugify("sys", systemName)),
                DisplayName.From(systemName),
                containers.ToImmutable(),
                ImmutableList<C4Relationship>.Empty));
    }

    private static string InferComponentNamespace(string assemblyName, string fullNamespace)
    {
        if (string.IsNullOrWhiteSpace(fullNamespace))
        {
            return assemblyName;
        }

        if (fullNamespace.StartsWith(assemblyName + ".", StringComparison.Ordinal))
        {
            var suffix = fullNamespace[(assemblyName.Length + 1)..];
            var firstSeg = suffix.Split('.')[0];
            return assemblyName + "." + firstSeg;
        }

        return fullNamespace;
    }

    private static List<string> CollapseNamespaces(List<string> sortedNamespaces)
    {
        var roots = new List<string>();
        foreach (var ns in sortedNamespaces)
        {
            if (!roots.Any(r => SymbolResolver.NamespaceMatchesPrefix(ns, r)))
            {
                roots.Add(ns);
            }
        }

        return roots;
    }

    private static ComponentStereotype InferStereotype(string assemblyName, string name)
    {
        var lower = (assemblyName + "." + name).ToLowerInvariant();
        if (lower.Contains("contract") || lower.Contains("shared") || lower.Contains("events"))
        {
            return ComponentStereotype.SharedContract;
        }

        if (lower.Contains("infra") || lower.Contains("persistence") || lower.Contains("data") || lower.Contains("sql") || lower.Contains("http"))
        {
            return ComponentStereotype.InfrastructureAdapter;
        }

        if (lower.Contains("domain") || lower.Contains("core"))
        {
            return ComponentStereotype.DomainCore;
        }

        if (lower.Contains("api") || lower.Contains("web") || lower.Contains("cli") || lower.Contains("ui"))
        {
            return ComponentStereotype.Presentation;
        }

        return ComponentStereotype.ApplicationService;
    }

    private static string Slugify(string prefix, string raw)
    {
        var chars = raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var collapsed = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length > 100)
        {
            collapsed = collapsed[..100];
        }

        return string.IsNullOrWhiteSpace(collapsed) ? prefix + "-default" : $"{prefix}-{collapsed}";
    }

    private static string MakeRelativePath(string rootDirectory, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "in-memory.cs";
        }

        try
        {
            return Path.GetRelativePath(rootDirectory, filePath).Replace('\\', '/');
        }
        catch
        {
            return filePath.Replace('\\', '/');
        }
    }

    private static string? FindGitRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private sealed class EdgeAggregate
    {
        public int CallSiteCount { get; set; }
        public ConnascenceLevel MaxConnascence { get; set; } = ConnascenceLevel.Name;
        public HashSet<AllowedSymbolKind> ObservedKinds { get; } = [];
    }

    private sealed record DiscoveredTypeInfo(
        string AssemblyName,
        string Namespace,
        string TypeName,
        string? MarkerAttribute,
        string RelativeFilePath,
        int Line);

    private sealed class ArchitecturalReferenceWalker(
        SemanticModel semanticModel,
        string assemblyName,
        string relativeFilePath,
        ConcurrentBag<ObservedReference> observedBag,
        ConcurrentBag<DiscoveredTypeInfo> discoveredTypesBag) : CSharpSyntaxWalker
    {
        public override void VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            InspectTypeDeclaration(node);
            base.VisitClassDeclaration(node);
        }

        public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
        {
            InspectTypeDeclaration(node);
            base.VisitRecordDeclaration(node);
        }

        public override void VisitStructDeclaration(StructDeclarationSyntax node)
        {
            InspectTypeDeclaration(node);
            base.VisitStructDeclaration(node);
        }

        public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            InspectTypeDeclaration(node);
            base.VisitInterfaceDeclaration(node);
        }

        public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            InspectTypeDeclaration(node);
            base.VisitEnumDeclaration(node);
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (semanticModel.GetOperation(node) is IInvocationOperation inv)
            {
                var enclosing = FindEnclosingType(node);
                if (enclosing is not null)
                {
                    var conn = ClassifyInvocationConnascence(inv);
                    RecordTypeRef(enclosing, inv.TargetMethod.ContainingType, node, conn);
                    foreach (var ta in inv.TargetMethod.TypeArguments)
                    {
                        RecordTypeRef(enclosing, ta, node, ConnascenceLevel.Type);
                    }
                }
            }

            base.VisitInvocationExpression(node);
        }

        public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            if (semanticModel.GetOperation(node) is IObjectCreationOperation creation && creation.Type is not null)
            {
                var enclosing = FindEnclosingType(node);
                if (enclosing is not null)
                {
                    var conn = creation.Type is INamedTypeSymbol nt && nt.IsRecord
                        ? ConnascenceLevel.Type
                        : ConnascenceLevel.Execution;
                    RecordTypeRef(enclosing, creation.Type, node, conn);
                }
            }

            base.VisitObjectCreationExpression(node);
        }

        public override void VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
        {
            if (semanticModel.GetOperation(node) is IObjectCreationOperation creation && creation.Type is not null)
            {
                var enclosing = FindEnclosingType(node);
                if (enclosing is not null)
                {
                    var conn = creation.Type is INamedTypeSymbol nt && nt.IsRecord
                        ? ConnascenceLevel.Type
                        : ConnascenceLevel.Execution;
                    RecordTypeRef(enclosing, creation.Type, node, conn);
                }
            }

            base.VisitImplicitObjectCreationExpression(node);
        }

        public override void VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var op = semanticModel.GetOperation(node);
            var enclosing = FindEnclosingType(node);
            if (enclosing is not null)
            {
                if (op is IFieldReferenceOperation fieldRef)
                {
                    var conn = fieldRef.Field.ContainingType.TypeKind == TypeKind.Enum
                        ? ConnascenceLevel.Meaning
                        : (fieldRef.Field.IsReadOnly || fieldRef.Field.IsConst ? ConnascenceLevel.Type : ConnascenceLevel.Execution);
                    RecordTypeRef(enclosing, fieldRef.Field.ContainingType, node, conn);
                }
                else if (op is IPropertyReferenceOperation propRef)
                {
                    var conn = propRef.Property.SetMethod is not null && !propRef.Property.SetMethod.IsInitOnly
                        ? ConnascenceLevel.Execution
                        : ConnascenceLevel.Type;
                    RecordTypeRef(enclosing, propRef.Property.ContainingType, node, conn);
                }
            }

            base.VisitMemberAccessExpression(node);
        }

        private void InspectTypeDeclaration(BaseTypeDeclarationSyntax node)
        {
            if (semanticModel.GetDeclaredSymbol(node) is not INamedTypeSymbol typeSymbol)
            {
                return;
            }

            var ns = GetNamespace(typeSymbol);
            var marker = ExtractComponentMarker(typeSymbol);
            var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

            discoveredTypesBag.Add(new DiscoveredTypeInfo(
                assemblyName,
                ns,
                typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                marker,
                relativeFilePath,
                Math.Max(1, line)));

            if (typeSymbol.BaseType is { SpecialType: SpecialType.None } baseType)
            {
                RecordTypeRef(typeSymbol, baseType, node, ConnascenceLevel.Type);
            }

            foreach (var iface in typeSymbol.Interfaces)
            {
                RecordTypeRef(typeSymbol, iface, node, ConnascenceLevel.Name);
            }

            foreach (var member in typeSymbol.GetMembers())
            {
                if (member.IsImplicitlyDeclared)
                {
                    continue;
                }

                var memberSyntax = member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() ?? node;
                switch (member)
                {
                    case IFieldSymbol field:
                        RecordTypeRef(typeSymbol, field.Type, memberSyntax, ClassifyTypeConnascence(field.Type));
                        break;
                    case IPropertySymbol prop:
                        RecordTypeRef(typeSymbol, prop.Type, memberSyntax, ClassifyTypeConnascence(prop.Type));
                        break;
                    case IMethodSymbol method when method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor:
                        RecordTypeRef(typeSymbol, method.ReturnType, memberSyntax, ClassifyTypeConnascence(method.ReturnType));
                        foreach (var p in method.Parameters)
                        {
                            RecordTypeRef(typeSymbol, p.Type, memberSyntax, ClassifyTypeConnascence(p.Type));
                        }

                        break;
                }
            }
        }

        private INamedTypeSymbol? FindEnclosingType(SyntaxNode node)
        {
            var typeDecl = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault();
            return typeDecl is null ? null : semanticModel.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol;
        }

        private void RecordTypeRef(
            INamedTypeSymbol enclosingType,
            ITypeSymbol rawTargetType,
            SyntaxNode locationNode,
            ConnascenceLevel connascence)
        {
            if (rawTargetType is IArrayTypeSymbol arrayType)
            {
                RecordTypeRef(enclosingType, arrayType.ElementType, locationNode, connascence);
                return;
            }

            if (rawTargetType is not INamedTypeSymbol targetType || targetType.SpecialType != SpecialType.None)
            {
                return;
            }

            foreach (var arg in targetType.TypeArguments)
            {
                RecordTypeRef(enclosingType, arg, locationNode, ClassifyTypeConnascence(arg));
            }

            var targetAsm = targetType.ContainingAssembly?.Name ?? string.Empty;
            var targetNs = GetNamespace(targetType);
            var enclosingNs = GetNamespace(enclosingType);
            var line = Math.Max(1, locationNode.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
            var snippet = locationNode.ToString().Split('\n')[0].Trim();
            if (snippet.Length > 140)
            {
                snippet = snippet[..140];
            }

            observedBag.Add(new ObservedReference(
                relativeFilePath,
                PositiveLineNumber.From(line),
                enclosingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                enclosingNs,
                assemblyName,
                ExtractComponentMarker(enclosingType),
                targetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                targetNs,
                targetAsm,
                ExtractComponentMarker(targetType),
                ClassifySymbolKind(targetType),
                connascence,
                snippet));
        }

        private static ConnascenceLevel ClassifyInvocationConnascence(IInvocationOperation inv)
        {
            var targetType = inv.TargetMethod.ContainingType;
            bool hasMagicLiteralArg = inv.Arguments.Any(a =>
                a.Value is ILiteralOperation lit && (lit.Type?.SpecialType == SpecialType.System_String || lit.Type?.SpecialType == SpecialType.System_Int32));

            if (targetType.TypeKind == TypeKind.Class && !targetType.IsStatic && !targetType.IsRecord)
            {
                return ConnascenceLevel.Execution;
            }

            if (hasMagicLiteralArg)
            {
                return ConnascenceLevel.Meaning;
            }

            return targetType.TypeKind == TypeKind.Interface
                ? ConnascenceLevel.Name
                : ConnascenceLevel.Type;
        }

        private static ConnascenceLevel ClassifyTypeConnascence(ITypeSymbol type)
        {
            if (type is not INamedTypeSymbol nt)
            {
                return ConnascenceLevel.Type;
            }

            if (nt.TypeKind == TypeKind.Interface || nt.TypeKind == TypeKind.Delegate)
            {
                return ConnascenceLevel.Name;
            }

            if (nt.TypeKind == TypeKind.Enum)
            {
                return ConnascenceLevel.Meaning;
            }

            if (nt.IsRecord || nt.TypeKind == TypeKind.Struct)
            {
                return ConnascenceLevel.Type;
            }

            return ConnascenceLevel.Execution;
        }

        private static AllowedSymbolKind ClassifySymbolKind(INamedTypeSymbol symbol)
        {
            if (symbol.TypeKind == TypeKind.Interface) return AllowedSymbolKind.Interface;
            if (symbol.TypeKind == TypeKind.Enum) return AllowedSymbolKind.Enum;
            if (symbol.TypeKind == TypeKind.Delegate) return AllowedSymbolKind.Delegate;
            if (symbol.IsRecord) return AllowedSymbolKind.Record;
            if (symbol.TypeKind == TypeKind.Struct) return AllowedSymbolKind.Struct;
            return AllowedSymbolKind.Class;
        }

        private static string GetNamespace(INamedTypeSymbol symbol)
        {
            var ns = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return ns == "<global namespace>" ? string.Empty : ns;
        }

        private static string? ExtractComponentMarker(INamedTypeSymbol symbol)
        {
            var fromType = FindComponentAttributeValue(symbol.GetAttributes());
            if (!string.IsNullOrWhiteSpace(fromType))
            {
                return fromType;
            }

            return symbol.ContainingAssembly is not null
                ? FindComponentAttributeValue(symbol.ContainingAssembly.GetAttributes())
                : null;
        }

        private static string? FindComponentAttributeValue(ImmutableArray<AttributeData> attrs)
        {
            foreach (var attr in attrs)
            {
                var name = attr.AttributeClass?.Name;
                if (name is "ComponentAttribute" or "Component"
                    && attr.ConstructorArguments.Length > 0
                    && attr.ConstructorArguments[0].Value is string id)
                {
                    return id;
                }
            }

            return null;
        }
    }
}
