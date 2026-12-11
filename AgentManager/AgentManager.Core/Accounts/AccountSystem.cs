using AgentManager.Core.Windows;

namespace AgentManager.Core.Accounts;

/// <summary>Everything <see cref="AccountGuard"/> does outside the manager's own files, so its tests never run a real command or touch a real console.</summary>
public interface IAccountSystem
{
    /// <param name="environment">Set on top of the manager's own, after the agent session variables are taken out.</param>
    CommandResult Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null);

    IReadOnlyList<(int Pid, string? CommandLine)> CodexProcesses();

    T WithConsole<T>(int pid, Func<IAgentConsole, T> work, Func<string, T> failed);

    void Wait(TimeSpan time);
}

public sealed class AccountSystem : IAccountSystem
{
    public CommandResult Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null)
    {
        return CommandRunner.Run(command, arguments, cwd, timeout, environment);
    }

    public IReadOnlyList<(int Pid, string? CommandLine)> CodexProcesses()
    {
        return LimitRecovery.CodexProcesses(ProcessTable.Capture()).ToList();
    }

    public T WithConsole<T>(int pid, Func<IAgentConsole, T> work, Func<string, T> failed)
    {
        return ConsoleInput.Attached(pid, work, failed);
    }

    public void Wait(TimeSpan time)
    {
        Thread.Sleep(time);
    }
}
