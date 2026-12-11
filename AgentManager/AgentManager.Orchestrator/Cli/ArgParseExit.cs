namespace AgentManager.Orchestrator.Cli;

/// <summary>argparse exiting: help on stdout with code 0, or usage plus "prog: error: ..." on stderr with code 2.</summary>
public sealed class ArgParseExit(int code, string stdout, string stderr) : Exception(stderr.Length > 0 ? stderr : stdout)
{
    public int Code { get; } = code;

    public string Stdout { get; } = stdout;

    public string Stderr { get; } = stderr;
}
