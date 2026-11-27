using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Core.Domain;
using Boxes.Core.Engines;
using Boxes.Roslyn.Serialization;

namespace Boxes.Cli.Commands;

/// <summary>
/// Stateless single-obligation prompt compiler for LLM agents (`c4 resolve`):
/// attaches a compiled ResolutionPromptPackage to one obligation via CLI flags,
/// writes .c4engine/prompts/obl-xxx.md &amp; .json, and promotes PendingResolution -> ReadyToExecute
/// automatically when the final open obligation is bound.
/// </summary>
public static class ResolveCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliArgs.Parse(args);
        var planPath = cli.Get("--plan") ?? Path.Combine(Directory.GetCurrentDirectory(), ".c4engine", "migration-plan.json");
        var oblIdRaw = cli.Get("--obligation");
        var promptText = cli.Get("--prompt");
        var patternRaw = cli.Get("--pattern") ?? "PortAndAdapter";

        if (string.IsNullOrWhiteSpace(oblIdRaw) || string.IsNullOrWhiteSpace(promptText))
        {
            const string usage = "Missing required options: --obligation <obl-001> --prompt \"<instructions>\" [--plan <migration-plan.json>] [--pattern <PortAndAdapter|EventDrivenLocalProjection|PrimitiveParameterPassing|AntiCorruptionLayer|Custom>] [--scaffold \"<compId:Kind:Name:Definition>\"] [--forbid \"<ns>\"] [--scoped-file \"<path>\"]";
            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = usage
            }, w => w.WriteLine(usage), isError: true);
            return 2;
        }

        if (!File.Exists(planPath))
        {
            var msg = $"MigrationPlan file not found: '{planPath}'.";
            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = msg
            }, w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var planRes = C4JsonSerializer.DeserializeMigrationPlan(await File.ReadAllTextAsync(planPath).ConfigureAwait(false));
        if (!planRes.IsSuccess)
        {
            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = planRes.Error.Message
            }, w => w.WriteLine(planRes.Error.Message), isError: true);
            return 2;
        }

        var plan = planRes.Value;
        var oblMatch = plan.Obligations.FirstOrDefault(o => string.Equals(o.Id.Value, oblIdRaw, StringComparison.OrdinalIgnoreCase));
        if (oblMatch.Id.Value is null)
        {
            var allOblIds = plan.Obligations.Select(o => o.Id.Value).ToImmutableList();
            var suggestion = AgentUxEngine.SuggestClosestId(oblIdRaw, allOblIds);
            var msg = suggestion is not null
                ? $"Obligation '{oblIdRaw}' not found. Did you mean '{suggestion}'?"
                : $"Obligation '{oblIdRaw}' not found. Open obligations: {string.Join(", ", allOblIds)}.";

            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = msg,
                suggestion,
                availableObligations = allOblIds.ToArray()
            }, w => w.WriteLine(msg), isError: true);
            return 2;
        }

        if (!Enum.TryParse<DecouplingPattern>(patternRaw, ignoreCase: true, out var pattern))
        {
            var validPatterns = Enum.GetNames<DecouplingPattern>().ToImmutableList();
            var suggestion = AgentUxEngine.SuggestClosestId(patternRaw, validPatterns);
            var msg = suggestion is not null
                ? $"Unknown decoupling pattern '{patternRaw}'. Did you mean '{suggestion}'?"
                : $"Unknown decoupling pattern '{patternRaw}'. Valid: {string.Join(", ", validPatterns)}.";

            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = msg,
                suggestion
            }, w => w.WriteLine(msg), isError: true);
            return 2;
        }

        var scaffolds = ImmutableList.CreateBuilder<ScaffoldContract>();
        foreach (var rawScaffold in cli.GetAll("--scaffold"))
        {
            // Format: targetComponentId:Kind:Name:Definition
            var parts = rawScaffold.Split(':', 4);
            if (parts.Length < 4
                || !ComponentId.TryFrom(parts[0]).IsValid
                || !Enum.TryParse<AllowedSymbolKind>(parts[1], true, out var kind))
            {
                var msg = $"Invalid --scaffold syntax '{rawScaffold}'. Expected 'targetComponentId:Interface|Record|Enum:Name:C# definition'.";
                AgentOutput.Emit(cli, "resolve", new
                {
                    schemaVersion = AgentOutput.SchemaVersion,
                    command = "resolve",
                    status = "error",
                    exitCode = 2,
                    error = msg
                }, w => w.WriteLine(msg), isError: true);
                return 2;
            }

            scaffolds.Add(new ScaffoldContract(ComponentId.From(parts[0]), kind, parts[2], parts[3]));
        }

        var compiled = PromptCompiler.CompilePromptPackage(
            oblMatch,
            pattern,
            scaffolds.ToImmutable(),
            cli.GetAll("--scoped-file").ToImmutableList(),
            cli.GetAll("--forbid").ToImmutableList(),
            promptText);

        if (!compiled.IsSuccess)
        {
            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 2,
                error = compiled.Error.Message
            }, w => w.WriteLine(compiled.Error.Message), isError: true);
            return 2;
        }

        var attached = MigrationPlanner.AttachResolutionPrompt(plan, compiled.Value);
        if (!attached.IsSuccess)
        {
            AgentOutput.Emit(cli, "resolve", new
            {
                schemaVersion = AgentOutput.SchemaVersion,
                command = "resolve",
                status = "error",
                exitCode = 1,
                error = attached.Error.Message
            }, w => w.WriteLine(attached.Error.Message), isError: true);
            return 1;
        }

        var updatedPlan = attached.Value;
        var fullPlanPath = Path.GetFullPath(planPath);
        var promptsDir = Path.Combine(Path.GetDirectoryName(fullPlanPath)!, "prompts");
        Directory.CreateDirectory(promptsDir);

        var promptMdPath = Path.Combine(promptsDir, $"{oblMatch.Id.Value}.md");
        var promptJsonPath = Path.Combine(promptsDir, $"{oblMatch.Id.Value}.json");
        await File.WriteAllTextAsync(fullPlanPath, C4JsonSerializer.SerializeMigrationPlan(updatedPlan)).ConfigureAwait(false);
        await File.WriteAllTextAsync(promptMdPath, PromptCompiler.RenderPromptMarkdown(oblMatch, compiled.Value)).ConfigureAwait(false);
        await File.WriteAllTextAsync(promptJsonPath, C4JsonSerializer.SerializePromptPackage(compiled.Value)).ConfigureAwait(false);

        var remainingIds = updatedPlan.Obligations.Where(o => !o.IsResolved).Select(o => o.Id.Value).ToArray();
        var nextCmd = updatedPlan.Status == MigrationPlanStatus.ReadyToExecute
            ? $"c4 apply --plan {planPath} --sln <App.sln>"
            : $"c4 resolve --plan {planPath} --obligation {remainingIds[0]} --pattern PortAndAdapter --prompt \"<instructions>\"";

        var payload = new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "resolve",
            status = updatedPlan.Status.ToString(),
            exitCode = 0,
            obligationId = oblMatch.Id.Value,
            pattern = pattern.ToString(),
            unresolvedCount = updatedPlan.UnresolvedCount.Value,
            remainingObligations = remainingIds,
            promptMarkdownPath = promptMdPath,
            promptJsonPath,
            nextCommands = new[] { nextCmd }
        };

        AgentOutput.Emit(cli, "resolve", payload, w =>
        {
            w.WriteLine($"-- OBLIGATION RESOLVED ({oblMatch.Id.Value}) ------------------");
            w.WriteLine($"  Plan Status    : {updatedPlan.Status}");
            w.WriteLine($"  Unresolved Left: {updatedPlan.UnresolvedCount.Value}");
            w.WriteLine($"  Prompt Artifact: {promptMdPath}");
            w.WriteLine($"  Next Command   : {nextCmd}");
        });

        return 0;
    }
}
