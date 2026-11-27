using System;
using System.IO;
using System.Threading.Tasks;
using Boxes.Roslyn.Extraction;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

public static class VerifyCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var flags = Program.ParseFlags(args);
        if (!flags.TryGetValue("--sln", out var slnPath) || string.IsNullOrWhiteSpace(slnPath))
        {
            Console.Error.WriteLine("Missing required option: --sln <path>");
            return 2;
        }

        var fullSln = Path.GetFullPath(slnPath);
        var repoRoot = Path.GetDirectoryName(fullSln) ?? Directory.GetCurrentDirectory();
        var baselinePath = flags.TryGetValue("--baseline", out var bp) && !string.IsNullOrWhiteSpace(bp)
            ? Path.GetFullPath(bp)
            : Path.Combine(repoRoot, "architecture.c4.json");

        if (!File.Exists(baselinePath))
        {
            Console.Error.WriteLine($"Baseline architecture file not found: {baselinePath}");
            return 2;
        }

        var parsed = C4JsonSerializer.DeserializeArchitecture(await File.ReadAllTextAsync(baselinePath).ConfigureAwait(false));
        if (!parsed.IsSuccess)
        {
            Console.Error.WriteLine($"Invalid architecture.c4.json: {parsed.Error.Message}");
            return 2;
        }

        var extraction = await SolutionExtractor.ExtractFromPathAsync(fullSln, parsed.Value, repoRoot).ConfigureAwait(false);
        var report = extraction.BaselineVerification!.Value;

        if (report.IsConformant)
        {
            Console.WriteLine($"PASS: Codebase conforms to '{baselinePath}' (0 errors, {report.WarningCount.Value} warnings).");
            foreach (var w in report.Findings)
            {
                Console.WriteLine($"  WARN [{w.DiagnosticId}] {w.FilePath}:{w.Line.Value} - {w.Message}");
            }

            return 0;
        }

        Console.Error.WriteLine($"FAIL: Architectural drift detected ({report.ErrorCount.Value} errors, {report.WarningCount.Value} warnings):");
        foreach (var f in report.Findings)
        {
            var level = f.IsError ? "ERROR" : "WARN ";
            Console.Error.WriteLine($"  {level} [{f.DiagnosticId}] {f.FilePath}:{f.Line.Value} - {f.Message}");
        }

        return 1;
    }
}
