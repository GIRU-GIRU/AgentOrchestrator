using System.Globalization;
using System.Text;

namespace AgentManager.Orchestrator.Py;

/// <summary>Python str operations where .NET differs: Python indexes code points, not UTF-16 units, and has its own whitespace set.</summary>
public static class PyStr
{
    /// <summary>s[:n]</summary>
    public static string Head(string s, int n)
    {
        if (n <= 0)
        {
            return "";
        }
        var count = 0;
        var i = 0;
        while (i < s.Length && count < n)
        {
            i += IsPair(s, i) ? 2 : 1;
            count++;
        }
        return i >= s.Length ? s : s[..i];
    }

    /// <summary>len(s)</summary>
    public static int Len(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i += IsPair(s, i) ? 2 : 1)
        {
            count++;
        }
        return count;
    }

    private static bool IsPair(string s, int i)
    {
        return char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
    }

    /// <summary>str.isspace for one character.</summary>
    public static bool IsSpace(char c)
    {
        return c switch
        {
            '\t' or '\n' or '\x0b' or '\x0c' or '\r' or '\x1c' or '\x1d' or '\x1e' or '\x1f' or ' ' or '\x85' or '\xa0' => true,
            '\u1680' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' => true,
            >= '\u2000' and <= '\u200a' => true,
            _ => false,
        };
    }

    public static string Strip(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsSpace(s[start]))
        {
            start++;
        }
        while (end > start && IsSpace(s[end - 1]))
        {
            end--;
        }
        return s[start..end];
    }

    /// <summary>s.strip(chars)</summary>
    public static string StripChars(string s, string chars)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && chars.Contains(s[start]))
        {
            start++;
        }
        while (end > start && chars.Contains(s[end - 1]))
        {
            end--;
        }
        return s[start..end];
    }

    /// <summary>s.split() with no separator.</summary>
    public static List<string> SplitWhitespace(string s)
    {
        var parts = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && IsSpace(s[i]))
            {
                i++;
            }
            var start = i;
            while (i < s.Length && !IsSpace(s[i]))
            {
                i++;
            }
            if (i > start)
            {
                parts.Add(s[start..i]);
            }
        }
        return parts;
    }

    public static string Lower(string s)
    {
        return s.ToLowerInvariant();
    }

    /// <summary>'%-Ns' % s</summary>
    public static string Ljust(string s, int width)
    {
        var length = Len(s);
        return length >= width ? s : s + new string(' ', width - length);
    }

    /// <summary>Python's code point ordering, used by sorted() on strings.</summary>
    public static int CompareCodePoints(string a, string b)
    {
        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            var ca = CodePointAt(a, i, out var la);
            var cb = CodePointAt(b, j, out var lb);
            if (ca != cb)
            {
                return ca < cb ? -1 : 1;
            }
            i += la;
            j += lb;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static int CodePointAt(string s, int index, out int length)
    {
        if (IsPair(s, index))
        {
            length = 2;
            return char.ConvertToUtf32(s[index], s[index + 1]);
        }
        length = 1;
        return s[index];
    }

    public static List<string> Sorted(IEnumerable<string> items)
    {
        var list = items.ToList();
        list.Sort(CompareCodePoints);
        return list;
    }

    /// <summary>repr(s)</summary>
    public static string Repr(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder();
        sb.Append(quote);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == quote || c == '\\')
            {
                sb.Append('\\').Append(c);
                continue;
            }
            switch (c)
            {
                case '\t':
                    sb.Append("\\t");
                    continue;
                case '\n':
                    sb.Append("\\n");
                    continue;
                case '\r':
                    sb.Append("\\r");
                    continue;
            }
            int codePoint = c;
            var width = 1;
            if (IsPair(s, i))
            {
                codePoint = char.ConvertToUtf32(c, s[i + 1]);
                width = 2;
            }
            if (IsPrintable(codePoint))
            {
                sb.Append(s, i, width);
            }
            else if (codePoint < 0x100)
            {
                sb.Append("\\x").Append(codePoint.ToString("x2", CultureInfo.InvariantCulture));
            }
            else if (codePoint < 0x10000)
            {
                sb.Append("\\u").Append(codePoint.ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append("\\U").Append(codePoint.ToString("x8", CultureInfo.InvariantCulture));
            }
            i += width - 1;
        }
        sb.Append(quote);
        return sb.ToString();
    }

    private static bool IsPrintable(int codePoint)
    {
        if (codePoint == ' ')
        {
            return true;
        }
        if (codePoint is >= 0xD800 and <= 0xDFFF)
        {
            return false;
        }
        var category = CharUnicodeInfo.GetUnicodeCategory(codePoint);
        return category switch
        {
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.SpaceSeparator => false,
            _ => true,
        };
    }

    /// <summary>Python's universal-newline read: CRLF and lone CR become LF.</summary>
    public static string TranslateNewlines(string s)
    {
        return s.IndexOf('\r') < 0 ? s : s.Replace("\r\n", "\n").Replace('\r', '\n');
    }
}
