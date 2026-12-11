using System.Globalization;
using System.Numerics;

namespace AgentManager.Orchestrator.Py;

/// <summary>Python's int(str): surrounding whitespace, a sign, any Unicode decimal digits, single underscores between digits.</summary>
public static class PyInt
{
    public static bool TryParse(string text, out long value)
    {
        value = 0;
        if (!TryParseBig(text, out var big))
        {
            return false;
        }
        value = big > long.MaxValue ? long.MaxValue : big < long.MinValue ? long.MinValue : (long)big;
        return true;
    }

    public static bool TryParseBig(string text, out BigInteger value)
    {
        value = BigInteger.Zero;
        var s = PyStr.Strip(text);
        var i = 0;
        var negative = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            negative = s[i] == '-';
            i++;
        }
        if (i >= s.Length)
        {
            return false;
        }
        var sawDigit = false;
        var lastUnderscore = false;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '_')
            {
                if (!sawDigit || lastUnderscore)
                {
                    return false;
                }
                lastUnderscore = true;
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.DecimalDigitNumber)
            {
                return false;
            }
            value = value * 10 + (int)CharUnicodeInfo.GetNumericValue(c);
            sawDigit = true;
            lastUnderscore = false;
        }
        if (!sawDigit || lastUnderscore)
        {
            return false;
        }
        if (negative)
        {
            value = -value;
        }
        return true;
    }
}
