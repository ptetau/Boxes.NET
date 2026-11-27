using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Health &amp; guardrail integrity checker (`c4 doctor`):
/// verifies architecture.c4.json schema, architecture.rules.json freshness,
/// MSBuild C4ArchitectureAnalyzer wiring, and unmapped symbols.
/// </summary>
public static class DoctorCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        var repoRoot = !string.IsNullOrWhiteSpace(slnPath)
            ? (Path.GetDirectoryName(Path.GetFullPath(slnPath)) ?? Directory.GetCurrentDirectory())
            : Directory.GetCurrentDirectory();

        var checks = new List<object>();
        var nextCommands = new List<string>();
        bool hasFailure = false;

        // 1. Check architecture.c4.json
        var baselinePath = Path.Combine(repoRoot, "architecture.c4.json");
        var rulesPath = Path.Combine(repoRoot, "architecture.rules.json");
        bool baselineValid = false;
        Boxes.Core.Domain.C4Architecture? baselineArch = null;

        if (!File.Exists(baselinePath))
        {
            hasFailure = true;
            checks.Add(new { name = "architecture.c4.json", status = "fail", message = "Missing canonical architecture.c4.json.", fix = $"c4 init --sln {slnPath ?? "<App.sln>"} --harden" });
            nextCommands.Add($"c4 init --sln {slnPath ?? "<App.sln>"} --harden");
        }
        else
        {
            var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false));
            if (!parsed.IsSuccess)
            {
                hasFailure = true;
                checks.Add(new { name = "architecture.c4.json", status = "fail", message = parsed.Error.Message, fix = "Fix invalid fields in architecture.c4.json." });
            }
            else
            {
                baselineValid = true;
                baselineArch = parsed.Value;
                checks.Add(new { name = "architecture.c4.json", status = "pass", message = $"Valid C4-IR v{parsed.Value.Version.Value} ({parsed.Value.System.Containers.Count} containers, {parsed.Value.System.Relationships.Count} edges)." });
            }
        }

        // 2. Check architecture.rules.json presence & freshness
        if (!File.Exists(rulesPath))
        {
            hasFailure = true;
            checks.Add(new { name = "architecture.rules.json", status = "fail", message = "Missing compiled architecture.rules.json for C4ArchitectureAnalyzer.", fix = $"c4 init --sln {slnPath ?? "<App.sln>"} --harden" });
        }
        else if (baselineValid && baselineArch.HasValue)
        {
            var expectedRules = C4JsonSerializer.SerializeRuleset(
                Projectors.CompileRuleset(baselineArch.Value, SymbolResolver.DefaultForbiddenInfraPrefixes()));
            var actualRules = await File.ReadAllTextAsync(rulesPath).ConfigureAwait(false);
            if (!string.Equals(expectedRules.Trim(), actualRules.Trim(), StringComparison.Ordinal))
            {
                hasFailure = true;
                checks.Add(new { name = "architecture.rules.json", status = "fail", message = "architecture.rules.json is stale (out of sync with architecture.c4.json).", fix = $"c4 extract --sln {slnPath ?? "<App.sln>"} --baseline architecture.c4.json --write-baseline" });
                nextCommands.Add($"c4 extract --sln {slnPath ?? "<App.sln>"} --baseline architecture.c4.json --write-baseline");
            }
            else
            {
                checks.Add(new { name = "architecture.rules.json", status = "pass", message = "Fresh and synchronized with architecture.c4.json." });
            }
        }

        // 3. Check MSBuild C4ArchitectureAnalyzer wiring in Directory.Build.props or .csproj files
        var msbuildFiles = Directory.EnumerateFiles(repoRoot, "Directory.Build.props", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(repoRoot, "*.csproj", SearchOption.AllDirectories))
            .Where(p => !p.Contains("/obj/", StringComparison.OrdinalIgnoreCase) && !p.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool hasAnalyzerWiring = false;
        bool hasAdditionalFileWiring = false;
        foreach (var file in msbuildFiles)
        {
            var content = await File.ReadAllTextAsync(file).ConfigureAwait(false);
            if (content.Contains("C4ArchitectureAnalyzer", StringComparison.OrdinalIgnoreCase)) hasAnalyzerWiring = true;
            if (content.Contains("architecture.rules.json", StringComparison.OrdinalIgnoreCase)) hasAdditionalFileWiring = true;
        }

        if (hasAnalyzerWiring && hasAdditionalFileWiring)
        {
            checks.Add(new { name = "msbuild.analyzer", status = "pass", message = "C4ArchitectureAnalyzer and AdditionalFiles(architecture.rules.json) are wired in MSBuild." });
        }
        else
        {
            checks.Add(new { name = "msbuild.analyzer", status = "warn", message = "C4ArchitectureAnalyzer.dll / AdditionalFiles(architecture.rules.json) not yet wired in Directory.Build.props.", fix = $"c4 init --sln {slnPath ?? "<App.sln>"} --harden" });
            nextCommands.Add($"c4 init --sln {slnPath ?? "<App.sln>"} --harden");
        }

        // 4. Optional live solution check if --sln supplied
        if (!string.IsNullOrWhiteSpace(slnPath) && baselineArch.HasValue)
        {
            var ext = await SolutionExtractor.ExtractFromPathAsync(Path.GetFullPath(slnPath), baselineArch.Value, repoRoot).ConfigureAwait(false);
            var report = ext.BaselineVerification!.Value;
            if (report.IsConformant)
            {
                checks.Add(new { name = "live.conformance", status = "pass", message = $"Codebase conforms to architecture.c4.json (0 errors, {report.WarningCount.Value} warnings)." });
            }
            else
            {
                hasFailure = true;
                checks.Add(new { name = "live.conformance", status = "fail", message = $"{report.ErrorCount.Value} architectural violation(s) detected.", fix = $"c4 verify --sln {slnPath} --format elm" });
                nextCommands.Add($"c4 verify --sln {slnPath} --format elm");
            }
        }

        int exitCode = hasFailure ? 1 : 0;
        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "doctor",
            status = hasFailure ? "unhealthy" : "healthy",
            exitCode,
            checks,
            nextCommands = nextCommands.Distinct(StringComparer.Ordinal).ToArray()
        };

        AgentOutput.Emit(cli, "doctor", payload, w =>
        {
            w.WriteLine($"-- BOXES DOCTOR ({(hasFailure ? "ISSUES FOUND" : "HEALTHY")}) ------------------");
            foreach (dynamic c in checks)
            {
                string badge = c.status switch { "pass" => "[PASS]", "warn" => "[WARN]", _ => "[FAIL]" };
                w.WriteLine($"  {badge} {c.name}: {c.message}");
            }
        }, isError: hasFailure);

        return exitCode;
    }
}
