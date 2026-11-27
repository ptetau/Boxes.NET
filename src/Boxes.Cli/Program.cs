using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Boxes.Cli.Commands;

namespace Boxes.Cli;

public static class Program
{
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
            "extract" => await ExtractCommand.RunAsync(rest).ConfigureAwait(false),
            "verify" => await VerifyCommand.RunAsync(rest).ConfigureAwait(false),
            "codesign" => await CoDesignCommand.RunAsync(rest).ConfigureAwait(false),
            "plan" => await PlanCommand.RunAsync(rest).ConfigureAwait(false),
            "apply" => await ApplyCommand.RunAsync(rest).ConfigureAwait(false),
            _ => UnknownCommand(command)
        };
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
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

            Commands:
              c4 extract  --sln <App.sln|App.csproj> [--baseline <architecture.c4.json>] [--out-dir <dir>] [--git-commits <N>]
              c4 verify   --sln <App.sln|App.csproj> [--baseline <architecture.c4.json>]
              c4 codesign --sln <App.sln|App.csproj> [--out <architecture.c4.json>] [--script <commands.txt>]
              c4 plan     --from <C4_v1.json> --to <C4_v2.json> [--sln <App.sln>] [--out <migration-plan.json>] [--resolve <prompts.json>] [--non-interactive]
              c4 apply    --plan <migration-plan.json> --sln <App.sln|App.csproj> [--agent-cmd <cmd>] [--git-checkpoint] [--run-tests]
            """);
    }
}
