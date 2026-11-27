using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Cli.Commands;
using Boxes.Core.Engines;

namespace Boxes.Cli;

public static class Program
{
    private static readonly ImmutableList<string> KnownCommands = ImmutableList.Create(
        "init", "status", "doctor", "extract", "verify", "query",
        "mutate", "codesign", "plan", "resolve", "apply", "explain");

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return command switch
        {
            "init" => await InitCommand.RunAsync(rest).ConfigureAwait(false),
            "status" => await StatusCommand.RunAsync(rest).ConfigureAwait(false),
            "doctor" => await DoctorCommand.RunAsync(rest).ConfigureAwait(false),
            "extract" => await ExtractCommand.RunAsync(rest).ConfigureAwait(false),
            "verify" => await VerifyCommand.RunAsync(rest).ConfigureAwait(false),
            "query" => await QueryCommand.RunAsync(rest).ConfigureAwait(false),
            "mutate" => await MutateCommand.RunAsync(rest).ConfigureAwait(false),
            "codesign" => await CoDesignCommand.RunAsync(rest).ConfigureAwait(false),
            "plan" => await PlanCommand.RunAsync(rest).ConfigureAwait(false),
            "resolve" => await ResolveCommand.RunAsync(rest).ConfigureAwait(false),
            "apply" => await ApplyCommand.RunAsync(rest).ConfigureAwait(false),
            "explain" => await ExplainCommand.RunAsync(rest).ConfigureAwait(false),
            _ => UnknownCommand(command, rest)
        };
    }

    private static int UnknownCommand(string command, string[] rest)
    {
        var cli = CliArgs.Parse(rest);
        var suggestion = AgentUxEngine.SuggestClosestId(command, KnownCommands);
        var msg = suggestion is not null
            ? $"Unknown command '{command}'. Did you mean '{suggestion}'?"
            : $"Unknown command '{command}'. Valid commands: {string.Join(", ", KnownCommands)}.";

        AgentOutput.Emit(cli, "error", new
        {
            schemaVersion = AgentOutput.SchemaVersion,
            command = "unknown",
            status = "error",
            exitCode = 2,
            error = msg,
            suggestion,
            validCommands = KnownCommands.ToArray()
        }, w =>
        {
            w.WriteLine(msg);
            PrintUsage();
        }, isError: true);

        return 2;
    }

    internal static Dictionary<string, string?> ParseFlags(string[] args)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                map[token] = args[i + 1];
                i++;
            }
            else
            {
                map[token] = "true";
            }
        }

        return map;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Boxes.NET — Architecture-as-Code & Deterministic C4 Refactoring Engine (v1.0)
            Agent-First Flags (supported on all commands):
              --format text|elm|json   Output format (default: text; elm when BOXES_AGENT=1)
              --agent                  Append single-line <boxes-*>{...}</boxes-*> JSON envelope (or set BOXES_AGENT=1)
              --max-items <N>          Cap listed findings/smells/call-sites for tight token budgets

            Orientation & Diagnostics:
              c4 init     --sln <App.sln> [--harden] [--out-dir <dir>]
              c4 status   --sln <App.sln> [--fast]
              c4 doctor   --sln <App.sln>
              c4 query    --sln <App.sln> [--components | --smells | --cycles | --who-depends-on <id> | --dependencies-of <id> | --call-sites <src> --to <tgt>]
              c4 explain  --code <C4ARCH001|C4ARCH002|C4ARCH003|C4ARCH004|C4ERR001|all>

            Four-Stage Architecture-as-Code Loop:
              c4 extract  --sln <App.sln> [--baseline <c4.json>] [--out-dir <dir>] [--write-baseline] [--git-commits <N>]
              c4 verify   --sln <App.sln> [--baseline <c4.json>]
              c4 mutate   --in <c4_v1.json> --out <c4_v2.json> [--sln <App.sln>] --op "<mutation>" [--op ...] [--dry-run]
              c4 codesign --sln <App.sln> [--out <c4.json>] [--script <commands.txt>]
              c4 plan     --from <v1.json> --to <v2.json> [--sln <App.sln>] [--out <plan.json>] [--resolve <prompts.json>] [--non-interactive]
              c4 resolve  --plan <plan.json> --obligation <obl-001> --pattern <Pattern> --prompt "<text>" [--scaffold "<comp:Kind:Name:Def>"] [--forbid "<ns>"] [--scoped-file "<path>"]
              c4 apply    --plan <plan.json> --sln <App.sln> [--agent-cmd <cmd>] [--git-checkpoint] [--run-tests]

            Exit Codes:
              0 = Success / Conformant / Verified
              1 = Architectural drift / Blocked gate / Sandbox violation / Unhealthy doctor check
              2 = Invalid arguments / Malformed JSON / Unknown ID (includes "Did you mean ...?")
            """);
    }
}
