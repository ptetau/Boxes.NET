using System;
using System.Collections.Immutable;
using System.Text;

namespace Boxes.Analyzer;

internal abstract class JsonValue
{
    public sealed class Obj(ImmutableDictionary<string, JsonValue> properties) : JsonValue
    {
        public ImmutableDictionary<string, JsonValue> Properties { get; } = properties;

        public string? GetString(string key) =>
            Properties.TryGetValue(key, out var val) && val is Str s ? s.Value : null;

        public bool? GetBool(string key) =>
            Properties.TryGetValue(key, out var val) && val is Bool b ? b.Value : null;

        public ImmutableArray<JsonValue> GetArray(string key) =>
            Properties.TryGetValue(key, out var val) && val is Arr a ? a.Items : ImmutableArray<JsonValue>.Empty;

        public ImmutableArray<string> GetStringArray(string key)
        {
            var arr = GetArray(key);
            var builder = ImmutableArray.CreateBuilder<string>(arr.Length);
            foreach (var item in arr)
            {
                if (item is Str s)
                {
                    builder.Add(s.Value);
                }
            }

            return builder.ToImmutable();
        }
    }

    public sealed class Arr(ImmutableArray<JsonValue> items) : JsonValue
    {
        public ImmutableArray<JsonValue> Items { get; } = items;
    }

    public sealed class Str(string value) : JsonValue
    {
        public string Value { get; } = value;
    }

    public sealed class Bool(bool value) : JsonValue
    {
        public bool Value { get; } = value;
    }

    public sealed class Num(string raw) : JsonValue
    {
        public string Raw { get; } = raw;
    }

    public sealed class Null : JsonValue
    {
        public static readonly Null Instance = new();
    }
}

/// <summary>
/// Zero-dependency pure recursive-descent JSON parser so C4ArchitectureAnalyzer.dll
/// runs standalone inside csc/VBCSCompiler without external assembly bindings.
/// </summary>
internal static class MinimalJson
{
    public static JsonValue? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int pos = 0;
        var parsed = ParseValue(text, ref pos);
        return parsed;
    }

    private static void SkipWhitespace(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos]))
        {
            pos++;
        }
    }

    private static JsonValue? ParseValue(string s, ref int pos)
    {
        SkipWhitespace(s, ref pos);
        if (pos >= s.Length)
        {
            return null;
        }

        char c = s[pos];
        return c switch
        {
            '{' => ParseObject(s, ref pos),
            '[' => ParseArray(s, ref pos),
            '"' => ParseString(s, ref pos),
            't' or 'f' => ParseBool(s, ref pos),
            'n' => ParseNull(s, ref pos),
            '-' or (>= '0' and <= '9') => ParseNumber(s, ref pos),
            _ => null
        };
    }

    private static JsonValue? ParseObject(string s, ref int pos)
    {
        pos++; // '{'
        var builder = ImmutableDictionary.CreateBuilder<string, JsonValue>(StringComparer.OrdinalIgnoreCase);
        SkipWhitespace(s, ref pos);
        if (pos < s.Length && s[pos] == '}')
        {
            pos++;
            return new JsonValue.Obj(builder.ToImmutable());
        }

        while (pos < s.Length)
        {
            SkipWhitespace(s, ref pos);
            var keyNode = ParseString(s, ref pos) as JsonValue.Str;
            if (keyNode == null)
            {
                return null;
            }

            SkipWhitespace(s, ref pos);
            if (pos >= s.Length || s[pos] != ':')
            {
                return null;
            }

            pos++;
            var val = ParseValue(s, ref pos);
            if (val == null)
            {
                return null;
            }

            builder[keyNode.Value] = val;
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ',')
            {
                pos++;
                continue;
            }

            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return new JsonValue.Obj(builder.ToImmutable());
            }

            return null;
        }

        return null;
    }

    private static JsonValue? ParseArray(string s, ref int pos)
    {
        pos++; // '['
        var builder = ImmutableArray.CreateBuilder<JsonValue>();
        SkipWhitespace(s, ref pos);
        if (pos < s.Length && s[pos] == ']')
        {
            pos++;
            return new JsonValue.Arr(builder.ToImmutable());
        }

        while (pos < s.Length)
        {
            var item = ParseValue(s, ref pos);
            if (item == null)
            {
                return null;
            }

            builder.Add(item);
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ',')
            {
                pos++;
                continue;
            }

            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return new JsonValue.Arr(builder.ToImmutable());
            }

            return null;
        }

        return null;
    }

    private static JsonValue? ParseString(string s, ref int pos)
    {
        if (pos >= s.Length || s[pos] != '"')
        {
            return null;
        }

        pos++;
        var sb = new StringBuilder();
        while (pos < s.Length)
        {
            char c = s[pos++];
            if (c == '"')
            {
                return new JsonValue.Str(sb.ToString());
            }

            if (c == '\\' && pos < s.Length)
            {
                char esc = s[pos++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u' when pos + 4 <= s.Length:
                        if (int.TryParse(s.Substring(pos, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int code))
                        {
                            sb.Append((char)code);
                        }

                        pos += 4;
                        break;
                    default:
                        sb.Append(esc);
                        break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        return null;
    }

    private static JsonValue? ParseBool(string s, ref int pos)
    {
        if (pos + 4 <= s.Length && string.Compare(s, pos, "true", 0, 4, StringComparison.Ordinal) == 0)
        {
            pos += 4;
            return new JsonValue.Bool(true);
        }

        if (pos + 5 <= s.Length && string.Compare(s, pos, "false", 0, 5, StringComparison.Ordinal) == 0)
        {
            pos += 5;
            return new JsonValue.Bool(false);
        }

        return null;
    }

    private static JsonValue? ParseNull(string s, ref int pos)
    {
        if (pos + 4 <= s.Length && string.Compare(s, pos, "null", 0, 4, StringComparison.Ordinal) == 0)
        {
            pos += 4;
            return JsonValue.Null.Instance;
        }

        return null;
    }

    private static JsonValue? ParseNumber(string s, ref int pos)
    {
        int start = pos;
        while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] is '-' or '+' or '.' or 'e' or 'E'))
        {
            pos++;
        }

        return pos > start ? new JsonValue.Num(s.Substring(start, pos - start)) : null;
    }
}
