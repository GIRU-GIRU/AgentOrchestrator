using System.Globalization;
using System.Numerics;

namespace AgentManager.Orchestrator.Py;

/// <summary>Python value semantics for the loosely typed values orch.py passes around (JSON, hook payloads, meta).</summary>
public static class PyValue
{
    public static bool Truthy(object? value)
    {
        return value switch
        {
            null => false,
            bool b => b,
            long l => l != 0,
            int i => i != 0,
            double d => d != 0,
            BigInteger big => !big.IsZero,
            string s => s.Length > 0,
            PyDict dict => dict.Count > 0,
            List<object?> list => list.Count > 0,
            _ => true,
        };
    }

    public static object? Or(object? value, object? fallback)
    {
        return Truthy(value) ? value : fallback;
    }

    /// <summary>A value Python code calls str methods on: anything else raises in Python, so it throws here too.</summary>
    public static string AsStr(object? value)
    {
        if (value is string s)
        {
            return s;
        }
        throw new PyException("AttributeError", "'" + TypeName(value) + "' object has no attribute 'strip'");
    }

    public static PyDict AsDict(object? value)
    {
        if (value is PyDict dict)
        {
            return dict;
        }
        throw new PyException("AttributeError", "'" + TypeName(value) + "' object has no attribute 'get'");
    }

    /// <summary>A number used in arithmetic: Python would raise TypeError for anything that is not a number.</summary>
    public static double Num(object? value)
    {
        return value switch
        {
            bool b => b ? 1 : 0,
            long l => l,
            int i => i,
            double d => d,
            BigInteger big => (double)big,
            _ => throw new PyException("TypeError", "unsupported operand type(s) for -: 'float' and '" + TypeName(value) + "'"),
        };
    }

    /// <summary>Python's int(): truncates floats, parses strings.</summary>
    public static long ToInt(object? value)
    {
        switch (value)
        {
            case bool b:
                return b ? 1 : 0;
            case long l:
                return l;
            case int i:
                return i;
            case double d:
                return (long)Math.Truncate(d);
            case BigInteger big:
                return (long)big;
            case string s:
                if (PyInt.TryParse(s, out var parsed))
                {
                    return parsed;
                }
                throw new PyException("ValueError", "invalid literal for int() with base 10: " + PyStr.Repr(s));
            default:
                throw new PyException("TypeError", "int() argument must be a string, a bytes-like object or a real number, not '" + TypeName(value) + "'");
        }
    }

    public static string TypeName(object? value)
    {
        return value switch
        {
            null => "NoneType",
            bool => "bool",
            long or int or BigInteger => "int",
            double => "float",
            string => "str",
            PyDict => "dict",
            List<object?> => "list",
            _ => value.GetType().Name,
        };
    }

    /// <summary>Python's str() of a scalar, for values bound into TEXT columns or formatted with %s.</summary>
    public static string ToStr(object? value)
    {
        return value switch
        {
            null => "None",
            bool b => b ? "True" : "False",
            long l => l.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            BigInteger big => big.ToString(CultureInfo.InvariantCulture),
            double d => PyFloat.Repr(d),
            string s => s,
            _ => PyJson.Dumps(value),
        };
    }

    public static bool PyEquals(object? a, object? b)
    {
        if (a is string sa && b is string sb)
        {
            return string.Equals(sa, sb, StringComparison.Ordinal);
        }
        if (IsNumber(a) && IsNumber(b))
        {
            return Num(a) == Num(b);
        }
        if (a is null || b is null)
        {
            return a is null && b is null;
        }
        return Equals(a, b);
    }

    private static bool IsNumber(object? value)
    {
        return value is bool or long or int or double or BigInteger;
    }
}
