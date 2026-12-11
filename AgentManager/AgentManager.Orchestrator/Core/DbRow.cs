using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Core;

/// <summary>A result row read by column name, like sqlite3.Row. Values keep SQLite's storage class: long, double, string or null.</summary>
public sealed class DbRow(Dictionary<string, object?> values)
{
    public object? this[string column] => values[column];

    public bool Has(string column)
    {
        return values.ContainsKey(column);
    }

    public string Str(string column)
    {
        return values[column] switch
        {
            null => "",
            string s => s,
            var other => PyValue.ToStr(other),
        };
    }

    public long Int(string column)
    {
        return values[column] switch
        {
            null => 0,
            long l => l,
            double d => (long)d,
            string s => PyInt.TryParse(s, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    public double Real(string column)
    {
        return values[column] switch
        {
            null => 0,
            long l => l,
            double d => d,
            string s => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    public bool Truthy(string column)
    {
        return PyValue.Truthy(values[column]);
    }
}
