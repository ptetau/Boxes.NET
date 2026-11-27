using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Verifiable.Contracts;
using Boxes.Cli;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Execution;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Planning;
using Boxes.Roslyn.Serialization;
using Xunit;

namespace Boxes.Integration.Tests;

public sealed class EndToEndPipelineTests
{
    [Fact]
    public async Task FullFourStageArchitectureAsCodePipeline_SucceedsEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "boxes-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            // Arrange: create a real 3-project .NET 10 solution on disk:
            //   src/App.Contracts/App.Contracts.csproj
            //   src/App.Membership/App.Membership.csproj
            //   src/App.Billing.Core/App.Billing.Core.csproj (references Contracts AND Membership)
            var slnPath = await CreateSampleBillingSolutionAsync(tempRoot);

            // Initialize git history with a co-change commit across Billing + Membership
            InitializeSampleGitHistory(tempRoot);

            // --- MILESTONE 1 / ENGINE 1: Deterministic Extraction & Telemetry Profiler ---
            var extraction = await SolutionExtractor.ExtractFromPathAsync(slnPath, baseline: null, gitRepoPath: tempRoot);

            var v1 = extraction.DerivedArchitecture;
            Assert.Equal(3, v1.System.Containers.Count);
            Assert.NotEmpty(extraction.ObservedReferences);
            Assert.NotEmpty(extraction.CouplingMetrics);

            // Locate extracted component IDs for Billing.Invoicing, Contracts, and Membership
            var invoicingComp = v1.System.Containers
                .SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(ns => ns.Value.Contains("Invoicing", StringComparison.Ordinal)));
            var membershipComp = v1.System.Containers
                .SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(ns => ns.Value.Contains("Membership", StringComparison.Ordinal)));
            var contractsComp = v1.System.Containers
                .SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(ns => ns.Value.Contains("Contracts", StringComparison.Ordinal)));

            // Billing -> Membership edge was discovered with positive Git co-change score and Execution connascence!
            var billingToMembership = ConformanceVerifier.FindRelationship(v1.System.Relationships, invoicingComp.Id, membershipComp.Id);
            Assert.True(billingToMembership.HasValue);
            Assert.True(billingToMembership.Value.Telemetry.CallSiteCount.Value >= 1);
            Assert.True(billingToMembership.Value.Telemetry.GitCoChangeScore.Value > 0m);

            // --- MILESTONE 3 / ENGINE 2: Co-Design Studio (Smells + Atomic Mutations + Blast Radius) ---
            var smells = SmellDetector.DetectSmells(v1, UnitInterval.From(0.30m));
            Assert.Contains(smells, s => s.SourceComponentId == invoicingComp.Id && s.TargetComponentId == membershipComp.Id);

            // Author C4_v2: sever Billing -> Membership AND deterministically rename Invoicing namespace to InvoicingV2
            var severed = CoDesignEngine.SeverRelationship(v1, invoicingComp.Id, membershipComp.Id);
            Assert.True(severed.IsSuccess);

            var renamed = CoDesignEngine.RenameComponent(
                severed.Value,
                invoicingComp.Id,
                DisplayName.From("InvoicingV2"),
                NamespacePrefix.From("App.Billing.Core.InvoicingV2"));
            Assert.True(renamed.IsSuccess);

            var v2 = renamed.Value with { Version = SchemaVersion.From("2.0.0") };

            var blast = CoDesignEngine.ComputeBlastRadius(v1, v2, extraction.ObservedReferences);
            Assert.Equal(1, blast.DeterministicMoveCount.Value);
            Assert.Equal(1, blast.SeveredEdgeCount.Value);
            Assert.True(blast.AffectedCallSiteCount.Value >= 1);
            Assert.Equal(1, blast.UnresolvedObligationCount.Value);

            // --- MILESTONE 2 & 3 / ENGINE 3: Graph Diff, AST Context Slicing & Prompt Compiler ---
            var draftPlan = MigrationPlanner.ComputeMigrationPlan("plan-e2e-001", v1, v2, extraction.ObservedReferences);
            Assert.Equal(MigrationPlanStatus.PendingResolution, draftPlan.Status);
            Assert.Single(draftPlan.DeterministicOperations);
            Assert.Single(draftPlan.Obligations);

            // Slice Minimal AST Context via real Roslyn SemanticModel + DataFlowAnalysis!
            var slicedPlan = await AstContextSlicer.EnrichPlanWithSlicesAsync(draftPlan, slnPath);
            var obl = slicedPlan.Obligations[0];
            Assert.True(obl.ContextSlice.HasValue);
            Assert.Contains("GenerateInvoice", obl.ContextSlice.Value.CallerMethodBody);
            Assert.NotEmpty(obl.ContextSlice.Value.InputOutputTypes);

            // Execution gate MUST block while PendingResolution!
            var blockedRun = await MigrationRunner.RunAsync(
                slicedPlan,
                new MigrationRunOptions(slnPath, tempRoot),
                new NoOpCodingAgentRunner());
            Assert.False(blockedRun.IsSuccess);
            Assert.Equal(ArchitectureErrorCode.UnresolvedObligationsRemaining, blockedRun.Error.Code);

            // Compile Scoped Refactoring Prompt Package with MemberTierChangedEvent contract scaffold
            var promptPkg = PromptCompiler.CompilePromptPackage(
                obl,
                DecouplingPattern.EventDrivenLocalProjection,
                ImmutableList.Create(new ScaffoldContract(
                    contractsComp.Id,
                    AllowedSymbolKind.Record,
                    "MemberTierChangedEvent",
                    "public sealed record MemberTierChangedEvent(Guid MemberId, decimal DiscountRate, DateTimeOffset OccurredAt);")),
                ImmutableList<string>.Empty,
                ImmutableList.Create("App.Membership.*"),
                "Remove direct dependency on MembershipRepository from InvoiceGenerator and compute discount from MemberTierChangedEvent.");
            Assert.True(promptPkg.IsSuccess);

            var readyPlanRes = MigrationPlanner.AttachResolutionPrompt(slicedPlan, promptPkg.Value);
            Assert.True(readyPlanRes.IsSuccess);
            Assert.Equal(MigrationPlanStatus.ReadyToExecute, readyPlanRes.Value.Status);

            // --- MILESTONE 4 / ENGINE 4: Constrained Execution & Sandbox Verification ---

            // 4a. Prove that a rogue coding agent modifying an out-of-scope file is BLOCKED by the sandbox!
            var rogueAgent = new DelegateCodingAgentRunner(async (req, ct) =>
            {
                var forbiddenFile = Path.Combine(req.RepoRoot, "src", "App.Membership", "MembershipRepository.cs");
                await File.AppendAllTextAsync(forbiddenFile, Environment.NewLine + "// rogue edit", ct);
                return Result<Unit, ArchitectureError>.Ok(Unit.Value);
            });

            var rogueResult = await MigrationRunner.RunAsync(
                readyPlanRes.Value,
                new MigrationRunOptions(slnPath, tempRoot),
                rogueAgent);
            Assert.False(rogueResult.IsSuccess);
            Assert.Equal(ArchitectureErrorCode.InvalidScopeModification, rogueResult.Error.Code);

            // Revert rogue edit before running the valid scoped agent
            var membershipFile = Path.Combine(tempRoot, "src", "App.Membership", "MembershipRepository.cs");
            var membershipText = await File.ReadAllTextAsync(membershipFile);
            await File.WriteAllTextAsync(membershipFile, membershipText.Replace("// rogue edit", string.Empty).TrimEnd() + Environment.NewLine);

            // 4b. Run a compliant scoped agent that edits ONLY InvoiceGenerator.cs inside the allowed scope!
            var compliantAgent = new DelegateCodingAgentRunner(async (req, ct) =>
            {
                var invoicePath = Path.Combine(req.RepoRoot, "src", "App.Billing.Core", "Invoicing", "InvoiceGenerator.cs");
                var refactoredCode = """
                    using System;
                    using App.Contracts;

                    namespace App.Billing.Core.InvoicingV2;

                    public sealed class InvoiceGenerator
                    {
                        public InvoiceSummary GenerateInvoice(MemberTierChangedEvent snapshot, decimal subtotal)
                        {
                            var total = subtotal * (1m - snapshot.DiscountRate);
                            return new InvoiceSummary(snapshot.MemberId, total);
                        }
                    }
                    """;
                await File.WriteAllTextAsync(invoicePath, refactoredCode + Environment.NewLine, ct);
                return Result<Unit, ArchitectureError>.Ok(Unit.Value);
            });

            var finalRun = await MigrationRunner.RunAsync(
                readyPlanRes.Value,
                new MigrationRunOptions(slnPath, tempRoot, CreateGitCheckpoint: false, RunDotnetTest: false),
                compliantAgent);

            Assert.True(finalRun.IsSuccess, finalRun.IsSuccess ? string.Empty : finalRun.Error.Message);
            Assert.Equal(MigrationPlanStatus.Verified, finalRun.Value.VerifiedPlan.Status);
            Assert.True(finalRun.Value.PostConditionReport.IsConformant);

            // Verify Stage A scaffolded MemberTierChangedEvent.cs in App.Contracts!
            var scaffoldFile = Path.Combine(tempRoot, "src", "App.Contracts", "Contracts", "MemberTierChangedEvent.cs");
            Assert.True(File.Exists(scaffoldFile));

            // Verify Stage C generated all guardrail artifacts!
            Assert.True(File.Exists(finalRun.Value.Guardrails.ArchitectureJsonPath));
            Assert.True(File.Exists(finalRun.Value.Guardrails.RulesJsonPath));
            Assert.True(File.Exists(finalRun.Value.Guardrails.MermaidPath));
            Assert.True(File.Exists(finalRun.Value.Guardrails.NetArchTestPath));

            // Verify `c4 verify` CLI returns exit code 0 on the refactored codebase!
            var cliExit = await Program.Main(["verify", "--sln", slnPath, "--baseline", finalRun.Value.Guardrails.ArchitectureJsonPath]);
            Assert.Equal(0, cliExit);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task CliWorkflow_ExtractCoDesignPlanVerify_WorksEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "boxes-cli-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var slnPath = await CreateSampleBillingSolutionAsync(tempRoot);

            // 1. c4 extract --write-baseline
            var extractExit = await Program.Main(["extract", "--sln", slnPath, "--out-dir", tempRoot, "--write-baseline"]);
            Assert.Equal(0, extractExit);
            Assert.True(File.Exists(Path.Combine(tempRoot, "architecture.c4.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "architecture.rules.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "architecture.mmd")));
            Assert.True(File.Exists(Path.Combine(tempRoot, ".c4engine", "architecture.derived.json")));

            // 2. c4 verify against derived baseline passes with exit code 0
            var verifyOk = await Program.Main(["verify", "--sln", slnPath]);
            Assert.Equal(0, verifyOk);

            // 3. c4 codesign --script to sever Billing -> Membership and save architecture.v2.json
            var derived = C4JsonSerializer.DeserializeArchitecture(
                await File.ReadAllTextAsync(Path.Combine(tempRoot, ".c4engine", "architecture.derived.json"))).Value;
            var billingId = derived.System.Containers.SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(n => n.Value.Contains("Invoicing"))).Id.Value;
            var membershipId = derived.System.Containers.SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(n => n.Value.Contains("Membership"))).Id.Value;

            var v2Path = Path.Combine(tempRoot, "architecture.v2.json");
            var scriptPath = Path.Combine(tempRoot, "codesign.txt");
            await File.WriteAllTextAsync(scriptPath, $"""
                smells
                sever-rel {billingId} {membershipId}
                preview
                save {v2Path}
                quit
                """);

            var codesignExit = await Program.Main(["codesign", "--sln", slnPath, "--script", scriptPath]);
            Assert.Equal(0, codesignExit);
            Assert.True(File.Exists(v2Path));

            // 4. c4 verify against stricter v2 fails with exit code 1 (architectural drift detected!)
            var verifyFail = await Program.Main(["verify", "--sln", slnPath, "--baseline", v2Path]);
            Assert.Equal(1, verifyFail);

            // 5. c4 plan generates PendingResolution migration-plan.json
            var planPath = Path.Combine(tempRoot, ".c4engine", "migration-plan.json");
            var planExit = await Program.Main([
                "plan",
                "--from", Path.Combine(tempRoot, ".c4engine", "architecture.derived.json"),
                "--to", v2Path,
                "--sln", slnPath,
                "--out", planPath,
                "--non-interactive"
            ]);
            Assert.Equal(0, planExit);
            Assert.True(File.Exists(planPath));

            var loadedPlan = C4JsonSerializer.DeserializeMigrationPlan(await File.ReadAllTextAsync(planPath));
            Assert.True(loadedPlan.IsSuccess);
            Assert.Equal(MigrationPlanStatus.PendingResolution, loadedPlan.Value.Status);

            // 6. c4 apply MUST fail with exit code 1 while plan is PendingResolution!
            var applyBlocked = await Program.Main(["apply", "--plan", planPath, "--sln", slnPath]);
            Assert.Equal(1, applyBlocked);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task AgentUx_StatelessZeroReplWorkflow_WorksEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "boxes-agent-ux-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var slnPath = await CreateSampleBillingSolutionAsync(tempRoot);

            // 1. One-shot onboarding with MSBuild analyzer hardening (--format json)
            Assert.Equal(0, await Program.Main(["init", "--sln", slnPath, "--harden", "--format", "json"]));
            Assert.True(File.Exists(Path.Combine(tempRoot, "architecture.c4.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "architecture.rules.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "Directory.Build.props")));

            // 2. Orientation & health check
            Assert.Equal(0, await Program.Main(["status", "--sln", slnPath, "--format", "json"]));
            Assert.Equal(0, await Program.Main(["doctor", "--sln", slnPath, "--format", "json"]));
            Assert.Equal(0, await Program.Main(["explain", "--code", "C4ARCH004", "--format", "json"]));
            Assert.Equal(2, await Program.Main(["explain", "--code", "C4ARCH009", "--format", "json"]));

            // 3. Token-efficient targeted queries
            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--components", "--format", "json"]));
            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--smells", "--format", "json"]));
            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--cycles", "--format", "json"]));

            // Resolve actual extracted IDs
            var baseline = C4JsonSerializer.DeserializeArchitecture(
                await File.ReadAllTextAsync(Path.Combine(tempRoot, "architecture.c4.json"))).Value;
            var billingId = baseline.System.Containers.SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(n => n.Value.Contains("Invoicing"))).Id.Value;
            var membershipId = baseline.System.Containers.SelectMany(c => c.Components)
                .Single(c => c.Mapping.RootNamespaces.Any(n => n.Value.Contains("Membership"))).Id.Value;

            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--who-depends-on", membershipId, "--format", "json"]));
            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--dependencies-of", billingId, "--format", "json"]));
            Assert.Equal(0, await Program.Main(["query", "--sln", slnPath, "--call-sites", billingId, "--to", membershipId, "--format", "json"]));

            // 4. Stateless `c4 mutate`: typo returns exit code 2 with suggestion; valid op saves C4_v2
            var v2Path = Path.Combine(tempRoot, "architecture.v2.json");
            Assert.Equal(2, await Program.Main([
                "mutate", "--in", Path.Combine(tempRoot, "architecture.c4.json"), "--out", v2Path,
                "--op", $"sever-rel {billingId}-typo {membershipId}", "--format", "json"
            ]));

            Assert.Equal(0, await Program.Main([
                "mutate", "--in", Path.Combine(tempRoot, "architecture.c4.json"), "--out", v2Path,
                "--sln", slnPath,
                "--op", $"sever-rel {billingId} {membershipId}",
                "--format", "json"
            ]));
            Assert.True(File.Exists(v2Path));

            // 5. Verify with --format elm --agent reports drift (exit 1)
            Assert.Equal(1, await Program.Main(["verify", "--sln", slnPath, "--baseline", v2Path, "--format", "elm", "--agent"]));

            // 6. Stateless `c4 plan` + `c4 resolve` advances PendingResolution -> ReadyToExecute without any REPL!
            var planPath = Path.Combine(tempRoot, ".c4engine", "migration-plan.json");
            Assert.Equal(0, await Program.Main([
                "plan", "--from", Path.Combine(tempRoot, "architecture.c4.json"), "--to", v2Path,
                "--sln", slnPath, "--out", planPath, "--format", "json"
            ]));

            Assert.Equal(0, await Program.Main([
                "resolve", "--plan", planPath, "--obligation", "obl-001",
                "--pattern", "EventDrivenLocalProjection",
                "--forbid", "App.Membership.*",
                "--prompt", "Replace MembershipRepository call with local snapshot event.",
                "--format", "json"
            ]));

            var resolvedPlan = C4JsonSerializer.DeserializeMigrationPlan(await File.ReadAllTextAsync(planPath));
            Assert.True(resolvedPlan.IsSuccess);
            Assert.Equal(MigrationPlanStatus.ReadyToExecute, resolvedPlan.Value.Status);
            Assert.Equal(0, resolvedPlan.Value.UnresolvedCount.Value);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    private sealed class DelegateCodingAgentRunner(
        Func<ObligationExecutionRequest, CancellationToken, Task<Result<Unit, ArchitectureError>>> handler)
        : ICodingAgentRunner
    {
        public Task<Result<Unit, ArchitectureError>> ExecuteObligationAsync(
            ObligationExecutionRequest request,
            CancellationToken ct = default) => handler(request, ct);
    }

    private static async Task<string> CreateSampleBillingSolutionAsync(string root)
    {
        var contractsDir = Path.Combine(root, "src", "App.Contracts");
        var membershipDir = Path.Combine(root, "src", "App.Membership");
        var billingDir = Path.Combine(root, "src", "App.Billing.Core", "Invoicing");

        Directory.CreateDirectory(contractsDir);
        Directory.CreateDirectory(membershipDir);
        Directory.CreateDirectory(billingDir);

        await File.WriteAllTextAsync(Path.Combine(contractsDir, "App.Contracts.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(contractsDir, "InvoiceSummary.cs"), """
            using System;

            namespace App.Contracts;

            public sealed record InvoiceSummary(Guid MemberId, decimal Total);
            """);

        await File.WriteAllTextAsync(Path.Combine(membershipDir, "App.Membership.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(membershipDir, "MembershipRepository.cs"), """
            using System;

            namespace App.Membership;

            public sealed class MembershipRepository
            {
                public decimal GetDiscountRate(Guid memberId) => 0.10m;
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(root, "src", "App.Billing.Core", "App.Billing.Core.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\App.Contracts\App.Contracts.csproj" />
                <ProjectReference Include="..\App.Membership\App.Membership.csproj" />
              </ItemGroup>
            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(billingDir, "InvoiceGenerator.cs"), """
            using System;
            using App.Contracts;
            using App.Membership;

            namespace App.Billing.Core.Invoicing;

            public sealed class InvoiceGenerator
            {
                private readonly MembershipRepository _repo = new MembershipRepository();

                public InvoiceSummary GenerateInvoice(Guid memberId, decimal subtotal)
                {
                    var rate = _repo.GetDiscountRate(memberId);
                    var total = subtotal * (1m - rate);
                    return new InvoiceSummary(memberId, total);
                }
            }
            """);

        var slnPath = Path.Combine(root, "SampleBilling.sln");
        await File.WriteAllTextAsync(slnPath, """
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App.Contracts", "src\App.Contracts\App.Contracts.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App.Membership", "src\App.Membership\App.Membership.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App.Billing.Core", "src\App.Billing.Core\App.Billing.Core.csproj", "{33333333-3333-3333-3333-333333333333}"
            EndProject
            Global
            	GlobalSection(SolutionConfigurationPlatforms) = preSolution
            		Debug|Any CPU = Debug|Any CPU
            	EndGlobalSection
            EndGlobal
            """);

        // Restore projects once so MSBuildWorkspace resolves SDK references cleanly.
        Run("dotnet", $"restore \"{slnPath}\"", root);
        return slnPath;
    }

    private static void InitializeSampleGitHistory(string root)
    {
        Run("git", "init", root);
        Run("git", "config user.email test@boxes.local", root);
        Run("git", "config user.name BoxesTest", root);
        Run("git", "add -A", root);
        Run("git", "commit -m \"initial billing + membership\"", root);
    }

    private static void Run(string fileName, string args, string cwd)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(60_000);
    }
}
