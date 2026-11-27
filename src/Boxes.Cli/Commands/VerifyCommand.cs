using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Engines;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

public static class VerifyCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var slnPath = cli.Get("--sln");
        if (string.IsNullOrWhiteSpace(slnPath))
        {
            const string msg = "Missing required option: --sln <App.sln|App.csproj>";
            AgentOutput.Emit(cli, "verify", new { schemaVersion = AgentOutput.SchemaVersion, command = "verify", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory();
        var baselinePath = cli.Get("--baseline") is { Length: > 0 } bp
            ? Path.GetFullPath(bp)
            : Path.Combine(repoRoot, "architecture.c4.json");

        if (!File.Exists(baselinePath))
        {
            var msg = $"Baseline architecture file not found: '{baselinePath}'. Fix: run `c4 init --sln {slnPath} --harden`.";
            AgentOutput.Emit(cli, "verify", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "verify",
                status = "error",
                exitCode = 2,
                error = msg,
                nextCommands = new[] { $"c4 init --sln {slnPath} --harden" }
            }, w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false));
        if (!parsed.IsSuccess)
        {
            var msg = $"Invalid architecture.c4.json: {parsed.Error.Message}";
            AgentOutput.Emit(cli, "verify", new { schemaVersion = AgentOutput.SchemaVersion, command = "verify", status = "error", exitCode = 2, error = msg },
                w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var extraction = await SolutionExtractor.ExtractFromPathAsync(fullSln, parsed.Value, repoRoot).ConfigureAwait(false);
        var report = extraction.BaselineVerification!.Value;
        int exitCode = report.IsConformant ? 0 : 1;

        var cappedFindings = report.Findings.Take(cli.MaxItems).ToArray();
        var truncatedCount = Math.Max(0, report.Findings.Count - cappedFindings.Length);

        var nextCommands = report.IsConformant
            ? Array.Empty<string>()
            : new[]
            {
                $"c4 plan --from .c4engine/architecture.derived.json --to {baselinePath} --sln {slnPath} --non-interactive --format json",
                $"c4 explain --code {report.Findings[0].DiagnosticId} --format json"
            };

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "verify",
            status = report.IsConformant ? "conformant" : "drift_detected",
            exitCode,
            baselinePath,
            isConformant = report.IsConformant,
            errorCount = report.ErrorCount.Value,
            warningCount = report.WarningCount.Value,
            truncatedFindings = truncatedCount,
            findings = cappedFindings.Select(f =>
            {
                var help = AgentUxEngine.GetDiagnosticHelp(f.DiagnosticId);
                return new
                {
                    rule = f.DiagnosticId.ToString(),
                    severity = f.IsError ? "Error" : "Warning",
                    sourceComponentId = f.SourceComponentId?.Value,
                    targetComponentId = f.TargetComponentId?.Value,
                    symbol = f.SymbolName,
                    filePath = f.FilePath,
                    line = f.Line.Value,
                    message = f.Message,
                    why = help.WhyItExists,
                    fix = help.FixGuidance
                };
            }).ToArray(),
            nextCommands
        };

        var useElm = cli.GetFormat() == OutputFormat.Elm;

        AgentOutput.Emit(cli, "verify", payload, w =>
        {
            if (report.IsConformant)
            {
                w.WriteLine($"PASS: Codebase conforms to '{baselinePath}' (0 errors, {report.WarningCount.Value} warnings).");
                foreach (var f in cappedFindings)
                {
                    if (useElm) w.Write(AgentOutput.FormatElmFinding(f, repoRoot));
                    else w.WriteLine($"  WARN [{f.DiagnosticId}] {f.FilePath}:{f.Line.Value} - {f.Message}");
                }

                return;
            }

            w.WriteLine($"FAIL: Architectural drift detected ({report.ErrorCount.Value} errors, {report.WarningCount.Value} warnings):");
            foreach (var f in cappedFindings)
            {
                if (useElm)
                {
                    w.WriteLine();
                    w.Write(AgentOutput.FormatElmFinding(f, repoRoot));
                }
                else
                {
                    var level = f.IsError ? "ERROR" : "WARN ";
                    w.WriteLine($"  {level} [{f.DiagnosticId}] {f.FilePath}:{f.Line.Value} - {f.Message}");
                }
            }

            if (truncatedCount > 0)
            {
                w.WriteLine($"  ... and {truncatedCount} more finding(s) omitted (pass --max-items N to expand).");
            }
        }, isError: !report.IsConformant);

        return exitCode;
    }
}
