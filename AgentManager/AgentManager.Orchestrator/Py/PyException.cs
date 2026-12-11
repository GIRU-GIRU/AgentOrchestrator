namespace AgentManager.Orchestrator.Py;

/// <summary>An error Python would raise at the same point; Repr is what orch.py's %r of the exception prints.</summary>
public sealed class PyException : Exception
{
    public PyException(string pythonType, string message) : base(message)
    {
        PythonType = pythonType;
    }

    public string PythonType { get; }

    public string Repr => PythonType + "(" + PyStr.Repr(Message) + ")";
}
