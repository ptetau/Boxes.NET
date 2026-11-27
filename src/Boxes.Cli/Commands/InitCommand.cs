using System;
using System.IO;
using System.Threading.Tasks;
using Boxes.Core.Engines;
using Boxes.Roslyn.Execution;
using Boxes.Roslyn.Extraction;

namespace Boxes.Cli.Commands;

/// <summary>
/// One-command onboarding (`c4 init --sln App.sln [--harden]`):
/// extracts baseline C4-IR, compiles architecture.rules.json, renders architecture.mmd,
/// generates NetArchTest suite, and optionally wires C4ArchitectureAnalyzer.dll in Directory.Build.props.
/// </summary>
public static class InitCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        if (string.IsNullOrWhiteSpace(slnPath))
        {
            Console.Error.WriteLine("Missing required option: --sln <App.sln|App.csproj>");
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = cli.Get("--out-dir") is { Length: > 0 } outDir
            ? Path.GetFullPath(outDir)
            : (Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory());

        var ext = await SolutionExtractor.ExtractFromPathAsync(fullSln, baseline: null, gitRepoPath: repoRoot).ConfigureAwait(false);
        var guardrails = await GuardrailGenerator.GenerateAsync(ext.DerivedArchitecture, repoRoot).ConfigureAwait(false);

        bool hardenedProps = false;
        string? propsPath = null;
        if (cli.HasFlag("--harden"))
        {
            propsPath = Path.Combine(repoRoot, "Directory.Build.props");
            var analyzerDll = ResolveAnalyzerDllPath();
            var relAnalyzer = Path.GetRelativePath(repoRoot, analyzerDll).Replace('\\', '/');

            if (!File.Exists(propsPath))
            {
                var propsXml = $"""
                    <Project>
                      <ItemGroup Condition="Exists('$(MSBuildThisFileDirectory)architecture.rules.json')">
                        <AdditionalFiles Include="$(MSBuildThisFileDirectory)architecture.rules.json" />
                        <Analyzer Include="$(MSBuildThisFileDirectory){relAnalyzer}" />
                      </ItemGroup>
                    </Project>
                    """;
                await File.WriteAllTextAsync(propsPath, propsXml + Environment.NewLine).ConfigureAwait(false);
                hardenedProps = true;
            }
            else
            {
                var existing = await File.ReadAllTextAsync(propsPath).ConfigureAwait(false);
                if (!existing.Contains("C4ArchitectureAnalyzer", StringComparison.OrdinalIgnoreCase)
                    && existing.Contains("</Project>", StringComparison.OrdinalIgnoreCase))
                {
                    var snippet = $"""

                      <ItemGroup Condition="Exists('$(MSBuildThisFileDirectory)architecture.rules.json')">
                        <AdditionalFiles Include="$(MSBuildThisFileDirectory)architecture.rules.json" />
                        <Analyzer Include="$(MSBuildThisFileDirectory){relAnalyzer}" />
                      </ItemGroup>
                    </Project>
                    """;
                    var updated = existing.Replace("</Project>", snippet, StringComparison.OrdinalIgnoreCase);
                    await File.WriteAllTextAsync(propsPath, updated).ConfigureAwait(false);
                    hardenedProps = true;
                }
            }
        }

        var nextCmd = ext.Smells.Count > 0
            ? $"c4 query --sln {slnPath} --smells --format json"
            : $"c4 verify --sln {slnPath} --format elm";

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "init",
            status = "initialized",
            exitCode = 0,
            containers = ext.DerivedArchitecture.System.Containers.Count,
            components = AgentUxEngine.CollectAllComponentIds(ext.DerivedArchitecture).Count,
            relationships = ext.DerivedArchitecture.System.Relationships.Count,
            smells = ext.Smells.Count,
            hardenedDirectoryBuildProps = hardenedProps,
            directoryBuildPropsPath = propsPath,
            artifacts = new
            {
                architectureJson = guardrails.ArchitectureJsonPath,
                rulesJson = guardrails.RulesJsonPath,
                mermaid = guardrails.MermaidPath,
                structurizrDsl = guardrails.StructurizrDslPath,
                netArchTest = guardrails.NetArchTestPath
            },
            nextCommands = new[] { nextCmd, $"c4 doctor --sln {slnPath} --format json" }
        };

        AgentOutput.Emit(cli, "init", payload, w =>
        {
            w.WriteLine("-- BOXES INITIALIZED -----------------------------------");
            w.WriteLine($"  architecture.c4.json    : {guardrails.ArchitectureJsonPath}");
            w.WriteLine($"  architecture.rules.json : {guardrails.RulesJsonPath}");
            w.WriteLine($"  architecture.mmd        : {guardrails.MermaidPath}");
            w.WriteLine($"  NetArchTest suite       : {guardrails.NetArchTestPath}");
            if (hardenedProps)
            {
                w.WriteLine($"  MSBuild Hardening       : wired in {propsPath}");
            }

            w.WriteLine($"  Detected Smells         : {ext.Smells.Count}");
            w.WriteLine($"  Next Command            : {nextCmd}");
        });

        return 0;
    }

    private static string ResolveAnalyzerDllPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidate = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Boxes.Analyzer", "bin", "Debug", "netstandard2.0", "C4ArchitectureAnalyzer.dll"));
        if (File.Exists(candidate)) return candidate;
        return Path.Combine(baseDir, "C4ArchitectureAnalyzer.dll");
    }
}
