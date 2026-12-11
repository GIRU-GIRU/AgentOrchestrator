namespace AgentManager.Orchestrator.Core;

/// <summary>One process of a snapshot; Start and Cmd are read lazily (null until asked) unless given.</summary>
public sealed class Proc
{
    public Proc(int pid, int ppid, string name, long? start = null, string? cmd = null)
    {
        Pid = pid;
        Ppid = ppid;
        Name = name.ToLowerInvariant();
        Start = start;
        Cmd = cmd;
    }

    public int Pid { get; }

    public int Ppid { get; }

    public string Name { get; }

    public long? Start { get; set; }

    public string? Cmd { get; set; }
}
