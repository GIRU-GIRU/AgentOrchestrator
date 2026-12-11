using System.Text;

namespace AgentManager.Orchestrator.Py;

/// <summary>The subset of Python's '%' formatting orch.py uses: %s and %d with an optional '-' flag and a width.</summary>
public static class PyFormat
{
    public static string Percent(string format, params object?[] args)
    {
        var sb = new StringBuilder();
        var next = 0;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c != '%')
            {
                sb.Append(c);
                continue;
            }
            i++;
            if (format[i] == '%')
            {
                sb.Append('%');
                continue;
            }
            var left = false;
            if (format[i] == '-')
            {
                left = true;
                i++;
            }
            var width = 0;
            while (char.IsAsciiDigit(format[i]))
            {
                width = width * 10 + (format[i] - '0');
                i++;
            }
            var value = args[next++];
            var text = format[i] switch
            {
                's' => PyValue.ToStr(value),
                'd' => PyValue.ToInt(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new FormatException("unsupported conversion %" + format[i]),
            };
            var pad = width - PyStr.Len(text);
            if (pad > 0 && !left)
            {
                sb.Append(' ', pad);
            }
            sb.Append(text);
            if (pad > 0 && left)
            {
                sb.Append(' ', pad);
            }
        }
        return sb.ToString();
    }
}
