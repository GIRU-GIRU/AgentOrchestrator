using System.Globalization;
using System.Numerics;
using System.Text;

namespace AgentManager.Orchestrator.Py;

/// <summary>
/// Python's json module: loads keeps int and float apart and key order, dumps writes the same bytes
/// (separators, indent layout, ensure_ascii escapes in lowercase hex, float repr). Values are null, bool,
/// long, BigInteger, double, string, List&lt;object?&gt; and PyDict.
/// </summary>
public static class PyJson
{
    public static object? Loads(string text)
    {
        if (text.Length > 0 && text[0] == '\ufeff')
        {
            throw new PyException("JSONDecodeError", "Unexpected UTF-8 BOM (decode using utf-8-sig): line 1 column 1 (char 0)");
        }
        var reader = new Reader(text);
        reader.SkipWhitespace();
        var value = reader.ReadValue();
        reader.SkipWhitespace();
        if (reader.Position != text.Length)
        {
            throw reader.Error("Extra data");
        }
        return value;
    }

    public static string Dumps(object? value, int? indent = null, bool ensureAscii = true)
    {
        var sb = new StringBuilder();
        Write(sb, value, indent, ensureAscii, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value, int? indent, bool ensureAscii, int level)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                return;
            case bool b:
                sb.Append(b ? "true" : "false");
                return;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                return;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                return;
            case BigInteger big:
                sb.Append(big.ToString(CultureInfo.InvariantCulture));
                return;
            case double d:
                sb.Append(FloatText(d));
                return;
            case string s:
                WriteString(sb, s, ensureAscii);
                return;
            case PyDict dict:
                WriteDict(sb, dict, indent, ensureAscii, level);
                return;
            case List<object?> list:
                WriteList(sb, list, indent, ensureAscii, level);
                return;
            case IEnumerable<string> strings:
                WriteList(sb, strings.Cast<object?>().ToList(), indent, ensureAscii, level);
                return;
            default:
                throw new PyException("TypeError", "Object of type " + value.GetType().Name + " is not JSON serializable");
        }
    }

    private static string FloatText(double d)
    {
        if (double.IsNaN(d))
        {
            return "NaN";
        }
        if (double.IsPositiveInfinity(d))
        {
            return "Infinity";
        }
        if (double.IsNegativeInfinity(d))
        {
            return "-Infinity";
        }
        return PyFloat.Repr(d);
    }

    private static void WriteDict(StringBuilder sb, PyDict dict, int? indent, bool ensureAscii, int level)
    {
        if (dict.Count == 0)
        {
            sb.Append("{}");
            return;
        }
        sb.Append('{');
        var inner = level + 1;
        var first = true;
        foreach (var pair in dict)
        {
            if (!first)
            {
                sb.Append(indent is null ? ", " : ",");
            }
            if (indent is not null)
            {
                sb.Append('\n').Append(' ', indent.Value * inner);
            }
            first = false;
            WriteString(sb, pair.Key, ensureAscii);
            sb.Append(": ");
            Write(sb, pair.Value, indent, ensureAscii, inner);
        }
        if (indent is not null)
        {
            sb.Append('\n').Append(' ', indent.Value * level);
        }
        sb.Append('}');
    }

    private static void WriteList(StringBuilder sb, List<object?> list, int? indent, bool ensureAscii, int level)
    {
        if (list.Count == 0)
        {
            sb.Append("[]");
            return;
        }
        sb.Append('[');
        var inner = level + 1;
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(indent is null ? ", " : ",");
            }
            if (indent is not null)
            {
                sb.Append('\n').Append(' ', indent.Value * inner);
            }
            Write(sb, list[i], indent, ensureAscii, inner);
        }
        if (indent is not null)
        {
            sb.Append('\n').Append(' ', indent.Value * level);
        }
        sb.Append(']');
    }

    private static void WriteString(StringBuilder sb, string s, bool ensureAscii)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                default:
                    if (c < 0x20 || (ensureAscii && c > 0x7e))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    private sealed class Reader(string text)
    {
        public int Position { get; private set; }

        public PyException Error(string what)
        {
            return ErrorAt(what, Position);
        }

        /// <summary>JSONDecodeError's text at a given index, which is not always where the reader stopped.</summary>
        public PyException ErrorAt(string what, int position)
        {
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < position && i < text.Length; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                    lineStart = i + 1;
                }
            }
            return new PyException("JSONDecodeError", what + ": line " + line + " column " + (position - lineStart + 1) + " (char " + position + ")");
        }

        public void SkipWhitespace()
        {
            while (Position < text.Length && text[Position] is ' ' or '\t' or '\n' or '\r')
            {
                Position++;
            }
        }

        public object? ReadValue()
        {
            if (Position >= text.Length)
            {
                throw Error("Expecting value");
            }
            var c = text[Position];
            switch (c)
            {
                case '"':
                    Position++;
                    return ReadString();
                case '{':
                    Position++;
                    return ReadObject();
                case '[':
                    Position++;
                    return ReadArray();
            }
            if (Matches("null"))
            {
                Position += 4;
                return null;
            }
            if (Matches("true"))
            {
                Position += 4;
                return true;
            }
            if (Matches("false"))
            {
                Position += 5;
                return false;
            }
            if (Matches("NaN"))
            {
                Position += 3;
                return double.NaN;
            }
            if (Matches("Infinity"))
            {
                Position += 8;
                return double.PositiveInfinity;
            }
            if (Matches("-Infinity"))
            {
                Position += 9;
                return double.NegativeInfinity;
            }
            return ReadNumber();
        }

        private bool Matches(string word)
        {
            return string.CompareOrdinal(text, Position, word, 0, word.Length) == 0;
        }

        private object? ReadNumber()
        {
            var start = Position;
            var i = Position;
            if (i < text.Length && text[i] == '-')
            {
                i++;
            }
            if (i >= text.Length || !IsDigit(text[i]))
            {
                throw Error("Expecting value");
            }
            if (text[i] == '0')
            {
                i++;
            }
            else
            {
                while (i < text.Length && IsDigit(text[i]))
                {
                    i++;
                }
            }
            var isFloat = false;
            if (i + 1 < text.Length && text[i] == '.' && IsDigit(text[i + 1]))
            {
                isFloat = true;
                i += 2;
                while (i < text.Length && IsDigit(text[i]))
                {
                    i++;
                }
            }
            if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
            {
                var j = i + 1;
                if (j < text.Length && (text[j] == '+' || text[j] == '-'))
                {
                    j++;
                }
                if (j < text.Length && IsDigit(text[j]))
                {
                    while (j < text.Length && IsDigit(text[j]))
                    {
                        j++;
                    }
                    isFloat = true;
                    i = j;
                }
            }
            Position = i;
            var literal = text[start..i];
            if (isFloat)
            {
                return double.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            var big = BigInteger.Parse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (big >= long.MinValue && big <= long.MaxValue)
            {
                return (long)big;
            }
            return big;
        }

        private static bool IsDigit(char c)
        {
            return c is >= '0' and <= '9';
        }

        /// <summary>
        /// CPython 3.13's _json.c scanstring: the reader stands just past the opening quote, and an unterminated string is
        /// reported at that quote.
        /// </summary>
        private string ReadString()
        {
            var begin = Position - 1;
            var sb = new StringBuilder();
            while (true)
            {
                if (Position >= text.Length)
                {
                    throw ErrorAt("Unterminated string starting at", begin);
                }
                var c = text[Position++];
                if (c == '"')
                {
                    return sb.ToString();
                }
                if (c < 0x20)
                {
                    Position--;
                    throw Error("Invalid control character at");
                }
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (Position >= text.Length)
                {
                    throw ErrorAt("Unterminated string starting at", begin);
                }
                var e = text[Position++];
                switch (e)
                {
                    case '"':
                        sb.Append('"');
                        break;
                    case '\\':
                        sb.Append('\\');
                        break;
                    case '/':
                        sb.Append('/');
                        break;
                    case 'b':
                        sb.Append('\b');
                        break;
                    case 'f':
                        sb.Append('\f');
                        break;
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 'r':
                        sb.Append('\r');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case 'u':
                        var unit = ReadHex4();
                        if (char.IsHighSurrogate(unit) && Position + 6 < text.Length && text[Position] == '\\' && text[Position + 1] == 'u')
                        {
                            var save = Position;
                            Position += 2;
                            var low = ReadHex4();
                            if (char.IsLowSurrogate(low))
                            {
                                sb.Append(unit).Append(low);
                                break;
                            }
                            Position = save;
                        }
                        sb.Append(unit);
                        break;
                    default:
                        Position -= 2;
                        throw Error("Invalid \\escape");
                }
            }
        }

        /// <summary>
        /// The four digits after a \u: _json.c wants room for them plus at least one more character (end >= len is an error)
        /// and reports any failure at the u, one before the reader.
        /// </summary>
        private char ReadHex4()
        {
            if (Position + 4 >= text.Length || !ushort.TryParse(text.AsSpan(Position, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit)
                || text.AsSpan(Position, 4).ContainsAny('+', '-'))
            {
                throw ErrorAt("Invalid \\uXXXX escape", Position - 1);
            }
            Position += 4;
            return (char)unit;
        }

        private PyDict ReadObject()
        {
            var dict = new PyDict();
            SkipWhitespace();
            if (Position < text.Length && text[Position] == '}')
            {
                Position++;
                return dict;
            }
            while (true)
            {
                if (Position >= text.Length || text[Position] != '"')
                {
                    throw Error("Expecting property name enclosed in double quotes");
                }
                Position++;
                var key = ReadString();
                SkipWhitespace();
                if (Position >= text.Length || text[Position] != ':')
                {
                    throw Error("Expecting ':' delimiter");
                }
                Position++;
                SkipWhitespace();
                dict[key] = ReadValue();
                SkipWhitespace();
                if (Position < text.Length && text[Position] == '}')
                {
                    Position++;
                    return dict;
                }
                if (Position >= text.Length || text[Position] != ',')
                {
                    throw Error("Expecting ',' delimiter");
                }
                var comma = Position++;
                SkipWhitespace();
                if (Position < text.Length && text[Position] == '}')
                {
                    throw ErrorAt("Illegal trailing comma before end of object", comma);
                }
            }
        }

        private List<object?> ReadArray()
        {
            var list = new List<object?>();
            SkipWhitespace();
            if (Position < text.Length && text[Position] == ']')
            {
                Position++;
                return list;
            }
            while (true)
            {
                SkipWhitespace();
                list.Add(ReadValue());
                SkipWhitespace();
                if (Position < text.Length && text[Position] == ']')
                {
                    Position++;
                    return list;
                }
                if (Position >= text.Length || text[Position] != ',')
                {
                    throw Error("Expecting ',' delimiter");
                }
                var comma = Position++;
                SkipWhitespace();
                if (Position < text.Length && text[Position] == ']')
                {
                    throw ErrorAt("Illegal trailing comma before end of array", comma);
                }
            }
        }
    }
}
