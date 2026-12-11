using AgentManager.Orchestrator;

namespace AgentManager.Orch;

public static class Program
{
    public static int Main(string[] args)
    {
        return OrchMain.Run(args, new OrchEnvironment());
    }
}
