using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Cli;

/// <summary>argparse's Namespace: dest to value (string, long, bool or null).</summary>
public sealed class ParsedArgs
{
    private readonly Dictionary<string, object?> _values;

    public ParsedArgs(Dictionary<string, object?> values)
    {
        _values = values;
    }

    public bool Has(string dest)
    {
        return _values.ContainsKey(dest);
    }

    public object? Get(string dest)
    {
        return _values.GetValueOrDefault(dest);
    }

    public void Set(string dest, object? value)
    {
        _values[dest] = value;
    }

    public string? StrOrNull(string dest)
    {
        return Get(dest) switch
        {
            null => null,
            string s => s,
            var other => PyValue.ToStr(other),
        };
    }

    public string Str(string dest)
    {
        return StrOrNull(dest) ?? "";
    }

    public long? IntOrNull(string dest)
    {
        return Get(dest) switch
        {
            null => null,
            var value => PyValue.ToInt(value),
        };
    }

    public long Int(string dest)
    {
        return IntOrNull(dest) ?? 0;
    }

    public bool Bool(string dest)
    {
        return PyValue.Truthy(Get(dest));
    }
}
