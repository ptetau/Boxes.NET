using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;

namespace Boxes.Cli.Commands;

/// <summary>
/// Instant structured architectural rule documentation for agents &amp; engineers (`c4 explain --code C4ARCH001|all`).
/// </summary>
public static class ExplainCommand
{
    public static Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var code = cli.Get("--code") ?? (cli.Positionals.Count > 0 ? cli.Positionals[0] : "all");

        if (string.Equals(code, "all", StringComparison.OrdinalIgnoreCase))
        {
            var entries = Enum.GetValues<ArchitectureDiagnosticId>()
                .Select(AgentUxEngine.GetDiagnosticHelp)
                .ToArray();

            var payload = new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "explain",
                status = "ok",
                exitCode = 0,
                diagnostics = entries.Select(e => new
                {
                    code = e.Id.ToString(),
                    title = e.BannerTitle,
                    severity = e.Severity,
                    whyItExists = e.WhyItExists,
                    fix = e.FixGuidance,
                    exampleCommand = e.ExampleFixCommand
                }).ToArray()
            };

            AgentOutput.Emit(cli, "explain", payload, w =>
            {
                foreach (var e in entries)
                {
                    w.WriteLine($"-- {e.Id}: {e.BannerTitle} ({e.Severity})");
                    w.WriteLine($"  Why: {e.WhyItExists}");
                    w.WriteLine($"  Fix: {e.FixGuidance}");
                    w.WriteLine($"  Try: {e.ExampleFixCommand}");
                    w.WriteLine();
                }
            });

            return Task.FromResult(0);
        }

        if (!Enum.TryParse<ArchitectureDiagnosticId>(code, ignoreCase: true, out var diagId))
        {
            var allCodes = Enum.GetNames<ArchitectureDiagnosticId>().ToImmutableList();
            var suggestion = AgentUxEngine.SuggestClosestId(code, allCodes);
            var msg = suggestion is not null
                ? $"Unknown diagnostic code '{code}'. Did you mean '{suggestion}'?"
                : $"Unknown diagnostic code '{code}'. Valid codes: {string.Join(", ", allCodes)}.";

            AgentOutput.Emit(cli, "explain", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "explain",
                status = "error",
                exitCode = 2,
                error = msg,
                suggestion
            }, w => w.WriteLine(msg), isError: true);

            return Task.FromResult(2);
        }

        var entry = AgentUxEngine.GetDiagnosticHelp(diagId);
        var singlePayload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "explain",
            status = "ok",
            exitCode = 0,
            code = entry.Id.ToString(),
            title = entry.BannerTitle,
            severity = entry.Severity,
            whyItExists = entry.WhyItExists,
            fix = entry.FixGuidance,
            exampleCommand = entry.ExampleFixCommand
        };

        AgentOutput.Emit(cli, "explain", singlePayload, w =>
        {
            w.WriteLine($"-- {entry.Id}: {entry.BannerTitle} ({entry.Severity})");
            w.WriteLine($"  Why this rule exists: {entry.WhyItExists}");
            w.WriteLine($"  Fix: {entry.FixGuidance}");
            w.WriteLine($"  Example command: {entry.ExampleFixCommand}");
        });

        return Task.FromResult(0);
    }
}
