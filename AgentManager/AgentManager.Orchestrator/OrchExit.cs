namespace AgentManager.Orchestrator;

/// <summary>Python's SystemExit(message): the message goes to stderr and the process exits with Code.</summary>
public sealed class OrchExit(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
