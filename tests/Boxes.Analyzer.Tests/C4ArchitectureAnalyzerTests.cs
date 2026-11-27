using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Boxes.Analyzer;
using Boxes.Attributes;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Serialization;
using Xunit;

namespace Boxes.Analyzer.Tests;

public sealed class C4ArchitectureAnalyzerTests
{
    private static string BuildSampleRulesJson()
    {
        var invoicing = new C4Component(
            ComponentId.From("cmp-invoicing"),
            DisplayName.From("Invoicing"),
            ComponentStereotype.DomainCore,
            new ComponentMapping(ImmutableList.Create(NamespacePrefix.From("App.Billing.Invoicing")), null),
            new ComponentRules(
                AllowExternalInfra: false,
                AllowedStereotypeTargets: ImmutableList.Create(ComponentStereotype.DomainCore, ComponentStereotype.SharedContract)));

        var contracts = new C4Component(
            ComponentId.From("cmp-contracts"),
            DisplayName.From("Contracts"),
            ComponentStereotype.SharedContract,
            new ComponentMapping(ImmutableList.Create(NamespacePrefix.From("App.Billing.Contracts")), null),
            new ComponentRules(false, ImmutableList.Create(ComponentStereotype.SharedContract)));

        var membership = new C4Component(
            ComponentId.From("cmp-membership"),
            DisplayName.From("Membership"),
            ComponentStereotype.ApplicationService,
            new ComponentMapping(ImmutableList.Create(NamespacePrefix.From("App.Billing.Membership")), null),
            new ComponentRules(true, ImmutableList<ComponentStereotype>.Empty));

        var container = new C4Container(
            ContainerId.From("cnt-app"),
            DisplayName.From("App"),
            ".NET 10 / C#",
            new ContainerMapping(AssemblyNameId.From("TestApp"), ProjectPath.From("TestApp.csproj")),
            ImmutableList.Create(invoicing, contracts, membership));

        var rel = new C4Relationship(
            RelationshipId.From("rel-01"),
            ComponentId.From("cmp-invoicing"),
            ComponentId.From("cmp-contracts"),
            "InProcess",
            ImmutableList.Create(AllowedSymbolKind.Interface, AllowedSymbolKind.Record, AllowedSymbolKind.Enum),
            new RelationshipTelemetry(NonNegativeCount.From(0), ConnascenceLevel.Name, false, UnitInterval.From(0m)));

        var arch = new C4Architecture(
            C4Architecture.DefaultSchemaUri,
            SchemaVersion.From("1.0.0"),
            new C4System(
                SystemId.From("sys-test"),
                DisplayName.From("Test"),
                ImmutableList.Create(container),
                ImmutableList.Create(rel)));

        var ruleset = Projectors.CompileRuleset(arch, SymbolResolver.DefaultForbiddenInfraPrefixes());
        return C4JsonSerializer.SerializeRuleset(ruleset);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string sourceCode, string rulesJson)
    {
        var tree = CSharpSyntaxTree.ParseText(sourceCode);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Net.Http.HttpClient).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(ComponentAttribute).Assembly.Location)
        };

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (var extraRef in new[] { "System.Runtime.dll", "netstandard.dll" })
        {
            var path = Path.Combine(runtimeDir, extraRef);
            if (File.Exists(path))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: "TestApp",
            syntaxTrees: [tree],
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var additionalFiles = ImmutableArray.Create<AdditionalText>(
            new InMemoryAdditionalText("architecture.rules.json", rulesJson));

        var analyzer = new C4ArchitectureAnalyzer();
        var withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(analyzer),
            new AnalyzerOptions(additionalFiles));

        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task ValidContractDependency_EmitsZeroDiagnostics()
    {
        var code = """
            namespace App.Billing.Contracts
            {
                public interface IInvoiceClock { int Now(); }
                public sealed record InvoiceDto(int Id);
            }

            namespace App.Billing.Invoicing
            {
                using App.Billing.Contracts;

                public sealed class InvoiceService
                {
                    public InvoiceDto Create(IInvoiceClock clock) => new InvoiceDto(clock.Now());
                }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Empty(diags);
    }

    [Fact]
    public async Task IllegalCrossComponentDependency_TriggersC4ARCH001()
    {
        var code = """
            namespace App.Billing.Membership
            {
                public interface IMemberRepo { string GetTier(); }
            }

            namespace App.Billing.Invoicing
            {
                using App.Billing.Membership;

                public sealed class InvoiceService
                {
                    public string Run(IMemberRepo repo) => repo.GetTier();
                }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Contains(diags, d => d.Id == "C4ARCH001" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task IllegalSymbolKindAcrossValidEdge_TriggersC4ARCH002()
    {
        var code = """
            namespace App.Billing.Contracts
            {
                public sealed class ConcreteHelper { public int Value() => 42; }
            }

            namespace App.Billing.Invoicing
            {
                using App.Billing.Contracts;

                public sealed class InvoiceService
                {
                    public int Compute() => new ConcreteHelper().Value();
                }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Contains(diags, d => d.Id == "C4ARCH002" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task UnmappedTypeInArchitecturalAssembly_TriggersC4ARCH003()
    {
        var code = """
            namespace App.Billing.Orphaned
            {
                public sealed class MysteryClass { }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Contains(diags, d => d.Id == "C4ARCH003" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task ForbiddenInfraDependency_TriggersC4ARCH004()
    {
        var code = """
            namespace App.Billing.Invoicing
            {
                using System.Net.Http;

                public sealed class LeakyDomainService
                {
                    private readonly HttpClient _client = new HttpClient();
                }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Contains(diags, d => d.Id == "C4ARCH004" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ExplicitComponentAttribute_OverridesNamespacePrefix()
    {
        var code = """
            using Boxes.Attributes;

            namespace App.Billing.Orphaned
            {
                [Component("cmp-contracts")]
                public sealed record TaggedContract(int Id);
            }

            namespace App.Billing.Invoicing
            {
                using App.Billing.Orphaned;

                public sealed class InvoiceService
                {
                    public TaggedContract Build() => new TaggedContract(1);
                }
            }
            """;

        var diags = await AnalyzeAsync(code, BuildSampleRulesJson());
        Assert.Empty(diags);
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }
}
