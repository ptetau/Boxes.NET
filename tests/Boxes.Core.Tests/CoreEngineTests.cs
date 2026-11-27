using System.Collections.Immutable;
using Verifiable.Contracts;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Serialization;
using Xunit;

namespace Boxes.Core.Tests;

public sealed class CoreEngineTests
{
    private static C4Architecture BuildSampleBillingArchitecture()
    {
        var invoicing = new C4Component(
            ComponentId.From("cmp-invoicing"),
            DisplayName.From("Invoicing Engine"),
            ComponentStereotype.DomainCore,
            new ComponentMapping(
                ImmutableList.Create(NamespacePrefix.From("App.Billing.Core.Invoicing")),
                "App.Architecture.ComponentAttribute(\"cmp-invoicing\")"),
            new ComponentRules(
                AllowExternalInfra: false,
                AllowedStereotypeTargets: ImmutableList.Create(ComponentStereotype.DomainCore, ComponentStereotype.SharedContract)));

        var billingContainer = new C4Container(
            ContainerId.From("cnt-billing"),
            DisplayName.From("Billing Core"),
            ".NET 10 / C#",
            new ContainerMapping(
                AssemblyNameId.From("App.Billing.Core"),
                ProjectPath.From("src/App.Billing.Core/App.Billing.Core.csproj")),
            ImmutableList.Create(invoicing));

        var contracts = new C4Component(
            ComponentId.From("cmp-contracts"),
            DisplayName.From("Shared Contracts"),
            ComponentStereotype.SharedContract,
            new ComponentMapping(
                ImmutableList.Create(NamespacePrefix.From("App.Contracts")),
                null),
            new ComponentRules(
                AllowExternalInfra: false,
                AllowedStereotypeTargets: ImmutableList.Create(ComponentStereotype.SharedContract)));

        var contractsContainer = new C4Container(
            ContainerId.From("cnt-contracts"),
            DisplayName.From("Shared Contracts"),
            ".NET 10 / C#",
            new ContainerMapping(
                AssemblyNameId.From("App.Contracts"),
                ProjectPath.From("src/App.Contracts/App.Contracts.csproj")),
            ImmutableList.Create(contracts));

        var membership = new C4Component(
            ComponentId.From("cmp-membership"),
            DisplayName.From("Membership Service"),
            ComponentStereotype.ApplicationService,
            new ComponentMapping(
                ImmutableList.Create(NamespacePrefix.From("App.Membership")),
                null),
            new ComponentRules(
                AllowExternalInfra: true,
                AllowedStereotypeTargets: ImmutableList<ComponentStereotype>.Empty));

        var membershipContainer = new C4Container(
            ContainerId.From("cnt-membership"),
            DisplayName.From("Membership"),
            ".NET 10 / C#",
            new ContainerMapping(
                AssemblyNameId.From("App.Membership"),
                ProjectPath.From("src/App.Membership/App.Membership.csproj")),
            ImmutableList.Create(membership));

        var relBillingContracts = new C4Relationship(
            RelationshipId.From("rel-01"),
            ComponentId.From("cmp-invoicing"),
            ComponentId.From("cmp-contracts"),
            "InProcess / Synchronous",
            ImmutableList.Create(AllowedSymbolKind.Interface, AllowedSymbolKind.Record, AllowedSymbolKind.Enum),
            new RelationshipTelemetry(
                NonNegativeCount.From(14),
                ConnascenceLevel.Type,
                false,
                UnitInterval.From(0.12m)));

        var relBillingMembership = new C4Relationship(
            RelationshipId.From("rel-02"),
            ComponentId.From("cmp-invoicing"),
            ComponentId.From("cmp-membership"),
            "InProcess / Synchronous",
            ImmutableList.Create(AllowedSymbolKind.Interface, AllowedSymbolKind.Class),
            new RelationshipTelemetry(
                NonNegativeCount.From(3),
                ConnascenceLevel.Execution,
                false,
                UnitInterval.From(0.65m)));

        return new C4Architecture(
            C4Architecture.DefaultSchemaUri,
            SchemaVersion.From("1.0.0"),
            new C4System(
                SystemId.From("sys-core"),
                DisplayName.From("Target System"),
                ImmutableList.Create(billingContainer, contractsContainer, membershipContainer),
                ImmutableList.Create(relBillingContracts, relBillingMembership)));
    }

    [Theory]
    [InlineData(0, 0, 0.0)]
    [InlineData(5, 0, 0.0)]
    [InlineData(0, 5, 1.0)]
    [InlineData(2, 2, 0.5)]
    [InlineData(3, 1, 0.25)]
    public void ComputeInstability_RespectsMartinFormulaAndBounds(int ca, int ce, decimal expected)
    {
        var metrics = TelemetryMath.CreateCouplingMetrics(
            ComponentId.From("cmp-x"),
            NonNegativeCount.From(ca),
            NonNegativeCount.From(ce));

        Assert.Equal(expected, metrics.Instability.Value);
        Assert.True(metrics.SatisfiesInstabilityBoundaryLaws());
    }

    [Fact]
    public void ClassifyExecutionMode_MatchesSection33Matrix()
    {
        Assert.Equal(ExecutionMode.Deterministic, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.RenameComponent));
        Assert.Equal(ExecutionMode.Deterministic, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.MoveComponentToContainer));
        Assert.Equal(ExecutionMode.Deterministic, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.AddRelationship));
        Assert.Equal(ExecutionMode.Hybrid, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.SplitComponent));
        Assert.Equal(ExecutionMode.Hybrid, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.InvertDependency));
        Assert.Equal(ExecutionMode.NonDeterministic, TelemetryMath.ClassifyExecutionMode(DiffOperationKind.SeverRelationship));
    }

    [Fact]
    public void SymbolResolver_EnforcesMarkerPrecedenceAndLongestNamespacePrefix()
    {
        var arch = BuildSampleBillingArchitecture();

        // Add a more specific sibling namespace component inside cnt-billing
        var subComp = new C4Component(
            ComponentId.From("cmp-invoicing-tax"),
            DisplayName.From("Tax Calculator"),
            ComponentStereotype.DomainCore,
            new ComponentMapping(ImmutableList.Create(NamespacePrefix.From("App.Billing.Core.Invoicing.Tax")), null),
            new ComponentRules(false, ImmutableList<ComponentStereotype>.Empty));

        var withTax = CoDesignEngine.AddComponent(arch, ContainerId.From("cnt-billing"), subComp);
        Assert.True(withTax.IsSuccess);

        // Longest prefix wins for App.Billing.Core.Invoicing.Tax.Rates
        var taxMatch = SymbolResolver.ResolveSymbol(withTax.Value, "App.Billing.Core", "App.Billing.Core.Invoicing.Tax.Rates", null);
        Assert.True(taxMatch.IsMapped);
        Assert.Equal("cmp-invoicing-tax", taxMatch.ComponentId!.Value.Value);
        Assert.False(taxMatch.MatchedByMarkerAttribute);

        // Explicit [Component("cmp-invoicing")] attribute overrides longest namespace prefix!
        var markerOverride = SymbolResolver.ResolveSymbol(withTax.Value, "App.Billing.Core", "App.Billing.Core.Invoicing.Tax.Rates", "cmp-invoicing");
        Assert.True(markerOverride.IsMapped);
        Assert.Equal("cmp-invoicing", markerOverride.ComponentId!.Value.Value);
        Assert.True(markerOverride.MatchedByMarkerAttribute);

        // Unmapped namespace in architectural assembly returns unmapped
        var unmapped = SymbolResolver.ResolveSymbol(withTax.Value, "App.Billing.Core", "App.Billing.Core.Legacy", null);
        Assert.False(unmapped.IsMapped);
        Assert.True(SymbolResolver.IsArchitecturalAssembly(withTax.Value, "App.Billing.Core"));
    }

    [Fact]
    public void SmellDetector_FlagsHighConnascenceAndHighCoChangeAcrossContainers()
    {
        var arch = BuildSampleBillingArchitecture();
        var smells = SmellDetector.DetectSmells(arch, UnitInterval.From(0.50m));

        Assert.Contains(smells, s => s.Kind == SmellKind.HighConnascenceAcrossContainers
                                     && s.SourceComponentId.Value == "cmp-invoicing"
                                     && s.TargetComponentId!.Value.Value == "cmp-membership");
        Assert.Contains(smells, s => s.Kind == SmellKind.HighTemporalCoChange
                                     && s.SourceComponentId.Value == "cmp-invoicing"
                                     && s.TargetComponentId!.Value.Value == "cmp-membership");
    }

    [Fact]
    public void MigrationPlanner_EnforcesGatedStateMachineAndLinearVerificationGate()
    {
        var v1 = BuildSampleBillingArchitecture();

        // Co-Design V2: Sever cmp-invoicing -> cmp-membership and rename cmp-invoicing
        var severed = CoDesignEngine.SeverRelationship(v1, ComponentId.From("cmp-invoicing"), ComponentId.From("cmp-membership"));
        Assert.True(severed.IsSuccess);
        var renamed = CoDesignEngine.RenameComponent(
            severed.Value,
            ComponentId.From("cmp-invoicing"),
            DisplayName.From("Billing Invoicing Engine"),
            NamespacePrefix.From("App.Billing.Core.InvoicingV2"));
        Assert.True(renamed.IsSuccess);
        var v2 = renamed.Value with { Version = SchemaVersion.From("2.0.0") };

        var observed = ImmutableList.Create(new ObservedReference(
            "src/App.Billing.Core/Invoicing/InvoiceGenerator.cs",
            PositiveLineNumber.From(42),
            "InvoiceGenerator",
            "App.Billing.Core.Invoicing",
            "App.Billing.Core",
            null,
            "IMemberRepository",
            "App.Membership",
            "App.Membership",
            null,
            AllowedSymbolKind.Interface,
            ConnascenceLevel.Execution,
            "memberRepo.GetActiveMemberAsync(id)"));

        // Blast radius preview reflects 1 deterministic rename, 1 severed edge, 1 call site, 1 obligation.
        var blast = CoDesignEngine.ComputeBlastRadius(v1, v2, observed);
        Assert.Equal(1, blast.DeterministicMoveCount.Value);
        Assert.Equal(1, blast.SeveredEdgeCount.Value);
        Assert.Equal(1, blast.AffectedCallSiteCount.Value);
        Assert.Equal(1, blast.UnresolvedObligationCount.Value);

        // Diff produces PendingResolution plan with 1 deterministic op + 1 unresolved obligation.
        var plan = MigrationPlanner.ComputeMigrationPlan("plan-billing-v2", v1, v2, observed);
        Assert.Equal(MigrationPlanStatus.PendingResolution, plan.Status);
        Assert.Equal(1, plan.UnresolvedCount.Value);
        Assert.Single(plan.DeterministicOperations);
        Assert.Single(plan.Obligations);

        // Gate MUST block execution while PendingResolution!
        var blocked = MigrationPlanner.BeginExecution(plan);
        Assert.False(blocked.IsSuccess);
        Assert.Equal(ArchitectureErrorCode.UnresolvedObligationsRemaining, blocked.Error.Code);

        // Compile ResolutionPromptPackage & attach -> transitions to ReadyToExecute!
        var obl = plan.Obligations[0];
        var pkgRes = PromptCompiler.CompilePromptPackage(
            obl,
            DecouplingPattern.EventDrivenLocalProjection,
            ImmutableList.Create(new ScaffoldContract(
                ComponentId.From("cmp-contracts"),
                AllowedSymbolKind.Record,
                "MemberTierChangedEvent",
                "public sealed record MemberTierChangedEvent(Guid MemberId, decimal DiscountRate, DateTimeOffset OccurredAt);")),
            ImmutableList<string>.Empty,
            ImmutableList.Create("App.Membership.*"),
            "Replace synchronous IMemberRepository lookup with local IMemberBillingSnapshotStore.");
        Assert.True(pkgRes.IsSuccess);
        Assert.Contains("src/App.Billing.Core/Invoicing/InvoiceGenerator.cs", pkgRes.Value.ScopedFiles);

        var readyRes = MigrationPlanner.AttachResolutionPrompt(plan, pkgRes.Value);
        Assert.True(readyRes.IsSuccess);
        Assert.Equal(MigrationPlanStatus.ReadyToExecute, readyRes.Value.Status);
        Assert.Equal(0, readyRes.Value.UnresolvedCount.Value);

        // Gate opens and issues [MustConsume] PendingVerificationGate token.
        var gateRes = MigrationPlanner.BeginExecution(readyRes.Value);
        Assert.True(gateRes.IsSuccess);

        // Consume token with passing post-condition VerificationReport -> transitions to Verified!
        var cleanReport = new VerificationReport(true, NonNegativeCount.From(0), NonNegativeCount.From(0), ImmutableList<VerificationFinding>.Empty);
        var verifiedRes = MigrationPlanner.CompleteVerification(readyRes.Value, gateRes.Value, cleanReport);
        Assert.True(verifiedRes.IsSuccess);
        Assert.Equal(MigrationPlanStatus.Verified, verifiedRes.Value.Status);
    }

    [Fact]
    public void PromptCompiler_ValidateFileScope_RejectsOutOfScopeModifications()
    {
        var scoped = ImmutableList.Create("src/App.Billing.Core/Invoicing/InvoiceGenerator.cs");
        var owningDirs = ImmutableList.Create("src/App.Billing.Core");

        var valid = PromptCompiler.ValidateFileScope(
            ImmutableList.Create(
                "src/App.Billing.Core/Invoicing/InvoiceGenerator.cs",
                "src/App.Billing.Core/Adapters/LocalSnapshotStore.cs"),
            scoped,
            owningDirs);
        Assert.True(valid.IsValid);
        Assert.Empty(valid.OutOfScopeFiles);

        var violation = PromptCompiler.ValidateFileScope(
            ImmutableList.Create(
                "src/App.Billing.Core/Invoicing/InvoiceGenerator.cs",
                "src/App.Membership/MemberRepository.cs"),
            scoped,
            owningDirs);
        Assert.False(violation.IsValid);
        Assert.Single(violation.OutOfScopeFiles, "src/App.Membership/MemberRepository.cs");
    }

    [Fact]
    public void ProjectorsAndJsonSerializer_RoundTripAndRenderDeterministically()
    {
        var arch = BuildSampleBillingArchitecture();

        var json = C4JsonSerializer.SerializeArchitecture(arch);
        var roundTripped = C4JsonSerializer.DeserializeArchitecture(json);
        Assert.True(roundTripped.IsSuccess);
        Assert.Equal(arch.System.Id, roundTripped.Value.System.Id);
        Assert.Equal(arch.System.Containers.Count, roundTripped.Value.System.Containers.Count);
        Assert.Equal(arch.System.Relationships.Count, roundTripped.Value.System.Relationships.Count);

        var mmd = Projectors.RenderMermaidC4(arch);
        Assert.Contains("C4Component", mmd);
        Assert.Contains("Container_Boundary(cnt_billing", mmd);
        Assert.Contains("Rel(cmp_invoicing, cmp_contracts", mmd);

        var dsl = Projectors.RenderStructurizrDsl(arch);
        Assert.Contains("softwareSystem \"Target System\"", dsl);
        Assert.Contains("cmp_invoicing -> cmp_contracts", dsl);

        var netArch = Projectors.GenerateNetArchTestSuite(arch);
        Assert.Contains("ArchitectureConformanceTests", netArch);
        Assert.Contains("ShouldNot().HaveDependencyOnAny(", netArch);
        Assert.Contains("Microsoft.EntityFrameworkCore", netArch);
    }

    [Fact]
    public void AgentUxEngine_ProvidesAccurateWorkflowGuidanceTypoRecoveryAndGraphQueries()
    {
        var arch = BuildSampleBillingArchitecture();

        // 1. Typo suggestion via Damerau-Levenshtein
        var ids = AgentUxEngine.CollectAllComponentIds(arch);
        Assert.Equal("cmp-invoicing", AgentUxEngine.SuggestClosestId("cmp-invoicng", ids));
        Assert.Equal("cmp-membership", AgentUxEngine.SuggestClosestId("membership", ids));

        // 2. Graph query helpers
        var deps = AgentUxEngine.FindDependenciesOf(arch, ComponentId.From("cmp-invoicing"));
        Assert.Equal(2, deps.Count);
        var dependents = AgentUxEngine.FindDependentsOf(arch, ComponentId.From("cmp-contracts"));
        Assert.Single(dependents);
        Assert.Equal("cmp-invoicing", dependents[0].SourceId.Value);

        // 3. Workflow next-step guidance
        var pendingGuidance = AgentUxEngine.RecommendNextStep(
            hasBaseline: false,
            hasRuleset: false,
            hasPlan: true,
            planStatus: MigrationPlanStatus.PendingResolution,
            unresolvedObligations: NonNegativeCount.From(2),
            verificationErrors: NonNegativeCount.From(0),
            smellCount: NonNegativeCount.From(0));
        Assert.True(pendingGuidance.IsBlocked);
        Assert.Equal("PlanResolution", pendingGuidance.Phase);
        Assert.Contains("c4 resolve", pendingGuidance.RecommendedCommand);

        var readyGuidance = AgentUxEngine.RecommendNextStep(
            hasBaseline: true,
            hasRuleset: true,
            hasPlan: true,
            planStatus: MigrationPlanStatus.ReadyToExecute,
            unresolvedObligations: NonNegativeCount.From(0),
            verificationErrors: NonNegativeCount.From(0),
            smellCount: NonNegativeCount.From(0));
        Assert.False(readyGuidance.IsBlocked);
        Assert.Contains("c4 apply", readyGuidance.RecommendedCommand);

        // 4. Diagnostic help covers every diagnostic ID
        foreach (var id in Enum.GetValues<ArchitectureDiagnosticId>())
        {
            var help = AgentUxEngine.GetDiagnosticHelp(id);
            Assert.False(string.IsNullOrWhiteSpace(help.BannerTitle));
            Assert.False(string.IsNullOrWhiteSpace(help.WhyItExists));
            Assert.False(string.IsNullOrWhiteSpace(help.FixGuidance));
        }
    }
}
