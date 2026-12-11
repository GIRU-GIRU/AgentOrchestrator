using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Core;

/// <summary>classify_command / classify_tool's result: a category, the grant kind it needs, and the extra flags.</summary>
public sealed class Classification(string? category, string? kind, PyDict flags)
{
    public string? Category { get; } = category;

    public string? Kind { get; } = kind;

    public PyDict Flags { get; } = flags;

    public static Classification None()
    {
        return new Classification(null, null, new PyDict());
    }

    public bool Flag(string name)
    {
        return PyValue.Truthy(Flags.Get(name));
    }
}
