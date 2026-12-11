using System.Globalization;
using System.Text;

namespace AgentManager.Orchestrator.Py;

/// <summary>Python's float repr (the shortest round-trip digits, fixed between 1e-4 and 1e16, always with a dot).</summary>
public static class PyFloat
{
    public static string Repr(double value)
    {
        if (double.IsNaN(value))
        {
            return "nan";
        }
        if (double.IsPositiveInfinity(value))
        {
            return "inf";
        }
        if (double.IsNegativeInfinity(value))
        {
            return "-inf";
        }
        if (value == 0)
        {
            return BitConverter.DoubleToInt64Bits(value) < 0 ? "-0.0" : "0.0";
        }
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = text[0] == '-';
        if (negative)
        {
            text = text[1..];
        }
        var exponent = 0;
        var ePos = text.IndexOfAny(['E', 'e']);
        var mantissa = text;
        if (ePos >= 0)
        {
            mantissa = text[..ePos];
            exponent = int.Parse(text[(ePos + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        var dot = mantissa.IndexOf('.');
        var integral = dot >= 0 ? mantissa[..dot] : mantissa;
        var fraction = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var all = integral + fraction;
        var stripped = all.TrimStart('0');
        var leadingZeros = all.Length - stripped.Length;
        var decimalPoint = integral.Length + exponent - leadingZeros;
        var digits = stripped.TrimEnd('0');
        if (digits.Length == 0)
        {
            digits = "0";
        }
        var sb = new StringBuilder();
        if (negative)
        {
            sb.Append('-');
        }
        if (decimalPoint <= -4 || decimalPoint > 16)
        {
            sb.Append(digits[0]);
            if (digits.Length > 1)
            {
                sb.Append('.').Append(digits, 1, digits.Length - 1);
            }
            var e = decimalPoint - 1;
            sb.Append('e').Append(e < 0 ? '-' : '+').Append(Math.Abs(e).ToString("00", CultureInfo.InvariantCulture));
        }
        else if (decimalPoint <= 0)
        {
            sb.Append("0.").Append('0', -decimalPoint).Append(digits);
        }
        else if (decimalPoint >= digits.Length)
        {
            sb.Append(digits).Append('0', decimalPoint - digits.Length).Append(".0");
        }
        else
        {
            sb.Append(digits, 0, decimalPoint).Append('.').Append(digits, decimalPoint, digits.Length - decimalPoint);
        }
        return sb.ToString();
    }

    /// <summary>'%.1f' % value</summary>
    public static string Fixed1(double value)
    {
        return value.ToString("F1", CultureInfo.InvariantCulture);
    }
}
