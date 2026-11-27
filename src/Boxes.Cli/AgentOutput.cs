using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boxes.Core.Domain;
using Boxes.Core.Engines;

namespace Boxes.Cli;

public enum OutputFormat
{
    Text = 0,
    Elm = 1,
    Json = 2
}

public sealed class CliArgs
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positionals = [];

    public static CliArgs Parse(string[] args)
    {
        var parsed = new CliArgs();
        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                if (!parsed._values.TryGetValue(token, out var list))
                {
                    list = [];
                    parsed._values[token] = list;
                }

                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    list.Add(args[++i]);
                }
                else
                {
                    list.Add("true");
                }
            }
            else
            {
                parsed._positionals.Add(token);
            }
        }

        return parsed;
    }

    public bool HasFlag(string name) => _values.ContainsKey(name);

    public string? Get(string name) =>
        _values.TryGetValue(name, out var list) && list.Count > 0 ? list[^1] : null;

    public IReadOnlyList<string> GetAll(string name) =>
        _values.TryGetValue(name, out var list) ? list : Array.Empty<string>();

    public IReadOnlyList<string> Positionals => _positionals;

    public OutputFormat GetFormat()
    {
        var raw = Get("--format");
        if (string.Equals(raw, "json", StringComparison.OrdinalIgnoreCase)) return OutputFormat.Json;
        if (string.Equals(raw, "elm", StringComparison.OrdinalIgnoreCase)) return OutputFormat.Elm;
        if (string.Equals(raw, "text", StringComparison.OrdinalIgnoreCase)) return OutputFormat.Text;
        return IsAgentMode ? OutputFormat.Elm : OutputFormat.Text;
    }

    public bool IsAgentMode =>
        HasFlag("--agent")
        || string.Equals(Environment.GetEnvironmentVariable("BOXES_AGENT"), "1", StringComparison.Ordinal);

    public int MaxItems
    {
        get
        {
            if (int.TryParse(Get("--max-items"), out var fromFlag) && fromFlag > 0) return fromFlag;
            if (int.TryParse(Environment.GetEnvironmentVariable("BOXES_MAX_ITEMS"), out var fromEnv) && fromEnv > 0) return fromEnv;
            return IsAgentMode ? 25 : 200;
        }
    }
}

public static class AgentOutput
{
    public const string SchemaVersion = "1.0";

    public static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static readonly JsonSerializerOptions CompactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Emits either pure JSON (--format json), or human/Elm text with an appended single-line
    /// &lt;boxes-&lt;tag&gt;&gt;{...}&lt;/boxes-&lt;tag&gt;&gt; envelope whenever BOXES_AGENT=1 or --agent is active.
    /// </summary>
    public static void Emit(
        CliArgs cli,
        string tag,
        object payload,
        Action<TextWriter> renderHuman,
        bool isError = false)
    {
        var writer = isError && cli.GetFormat() != OutputFormat.Json ? Console.Error : Console.Out;
        var format = cli.GetFormat();

        if (format == OutputFormat.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(payload, PrettyJson));
            return;
        }

        renderHuman(writer);

        if (cli.IsAgentMode)
        {
            var compact = JsonSerializer.Serialize(payload, CompactJson);
            Console.WriteLine($"<boxes-{tag}>{compact}</boxes-{tag}>");
        }
    }

    /// <summary>
    /// Renders an Elm-style architectural diagnostic block with numbered source snippet,
    /// caret underline, plain-English rationale ("Why this rule exists:"), and concrete Fix: line.
    /// </summary>
    public static string FormatElmFinding(VerificationFinding finding, string repoRoot)
    {
        var help = AgentUxEngine.GetDiagnosticHelp(finding.DiagnosticId);
        var severity = finding.IsError ? "ERROR" : "WARNING";
        var bannerTitle = $"-- {finding.DiagnosticId}: {help.BannerTitle} ";
        var padCount = Math.Max(4, 62 - bannerTitle.Length);
        var banner = $"{bannerTitle}{new string('-', padCount)} {finding.FilePath}:{finding.Line.Value}";

        var sb = new StringBuilder();
        sb.AppendLine(banner);
        sb.AppendLine();
        sb.AppendLine($"  [{severity}] {finding.Message}");

        var sourceLine = TryReadSourceLine(repoRoot, finding.FilePath, finding.Line.Value);
        if (!string.IsNullOrEmpty(sourceLine))
        {
            var lineNumStr = finding.Line.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var gutter = new string(' ', lineNumStr.Length);
            var trimmedStart = sourceLine.Length - sourceLine.TrimStart().Length;
            var highlightLen = Math.Max(1, sourceLine.Trim().Length);
            sb.AppendLine();
            sb.AppendLine($"  {gutter} |");
            sb.AppendLine($"  {lineNumStr} | {sourceLine}");
            sb.AppendLine($"  {gutter} | {new string(' ', trimmedStart)}{new string('^', Math.Min(highlightLen, 72))}");
        }

        sb.AppendLine();
        sb.AppendLine($"  Why this rule exists: {help.WhyItExists}");
        sb.AppendLine($"  Fix: {help.FixGuidance}");
        return sb.ToString();
    }

    public static string? TryReadSourceLine(string repoRoot, string relOrAbsPath, int oneBasedLine)
    {
        try
        {
            var fullPath = Path.IsPathRooted(relOrAbsPath)
                ? relOrAbsPath
                : Path.Combine(repoRoot, relOrAbsPath);
            if (!File.Exists(fullPath) || oneBasedLine < 1)
            {
                return null;
            }

            var lines = File.ReadLines(fullPath).Skip(oneBasedLine - 1).FirstOrDefault();
            return lines;
        }
        catch
        {
            return null;
        }
    }
}
