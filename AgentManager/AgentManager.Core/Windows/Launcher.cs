using System.Collections;
using System.Diagnostics;

namespace AgentManager.Core.Windows;

public static class Launcher
{
    private static readonly string[] SESSION_PREFIXES = ["CLAUDE", "CODEX"];

    /// <summary>
    /// What an agent's shell sets so its own tools print plain text. Inherited by a terminal, they turn Claude Code's
    /// whole window grey (a manager restarted from a Codex shell gets <c>NO_COLOR=1</c>, <c>TERM=dumb</c>).
    /// </summary>
    private static readonly HashSet<string> SESSION_SHELL_VARIABLES = new(StringComparer.OrdinalIgnoreCase) { "NO_COLOR", "TERM", "COLORTERM", "PAGER", "GIT_PAGER", "GH_PAGER" };

    public static string WindowsTerminal => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");

    /// <summary>
    /// Removes the variables an agent session sets for its own children. When the manager is started from inside an
    /// agent, they leak into every terminal it opens, and a resumed Claude then believes it is a child session and stops
    /// saving its transcript.
    /// </summary>
    public static IReadOnlyList<string> ForgetAgentSession()
    {
        var removed = new List<string>();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            if (IsSessionVariable(name))
            {
                Environment.SetEnvironmentVariable(name, null);
                removed.Add(name);
            }
        }

        return removed;
    }

    /// <summary>
    /// A Claude or Codex variable, or one of an agent shell's plain-output variables, that only this process has: one a
    /// parent agent set for its children. The same name set in the user's or the machine's environment is the user's own
    /// configuration and is kept.
    /// </summary>
    public static bool IsSessionVariable(string name)
    {
        var isAgentName = SESSION_PREFIXES.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) || SESSION_SHELL_VARIABLES.Contains(name);
        var isConfigured = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) is not null
            || Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine) is not null;
        return isAgentName && !isConfigured;
    }

    /// <summary>Whether the agent's CLI is on PATH or at its known install location (a bare name otherwise: <see cref="AgentCommand"/> falls back to it).</summary>
    public static bool IsInstalled(Model.AgentKind kind)
    {
        var command = AgentCommand(kind);
        return command.StartsWith('"') || command.Contains(Path.DirectorySeparatorChar) || IsOnPath(command);
    }

    private static bool IsOnPath(string name)
    {
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir.Trim(), name + ".exe")) || File.Exists(Path.Combine(dir.Trim(), name + ".cmd")));
    }

    /// <summary>The command that starts an agent: its name when it is on PATH, else the known install location.</summary>
    public static string AgentCommand(Model.AgentKind kind)
    {
        var name = kind switch
        {
            Model.AgentKind.Claude => "claude",
            Model.AgentKind.Antigravity => "agy",
            _ => "codex",
        };
        if (IsOnPath(name))
        {
            return name;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var known = kind switch
        {
            Model.AgentKind.Claude => Path.Combine(home, ".local", "bin", "claude.exe"),
            Model.AgentKind.Antigravity => Path.Combine(local, "agy", "bin", "agy.exe"),
            _ => Path.Combine(local, "Programs", "OpenAI", "Codex", "bin", "codex.exe"),
        };
        return File.Exists(known) ? "\"" + known + "\"" : name;
    }

    private static readonly HashSet<string> SHELLS = new(StringComparer.OrdinalIgnoreCase) { "cmd.exe", "powershell.exe", "pwsh.exe", "bash.exe", "sh.exe" };

    private static readonly HashSet<string> CONSOLE_HOSTS = new(StringComparer.OrdinalIgnoreCase) { "conhost.exe", "OpenConsole.exe" };

    /// <summary>The shell an agent runs in, when it was started from one: it outlives the agent and keeps its window open.</summary>
    public static (int Pid, long Start)? ShellOf(int pid, ProcessTable processes)
    {
        var parent = processes.Get(pid) is { } entry ? processes.Get(entry.ParentPid) : null;
        if (parent is null || !SHELLS.Contains(parent.Exe) || processes.StartTime(parent.Pid) > processes.StartTime(pid))
        {
            return null;
        }

        return (parent.Pid, processes.StartTime(parent.Pid));
    }

    /// <summary>
    /// Runs a command line in a new terminal window (Windows Terminal, else a console), in <paramref name="cwd"/>. The
    /// shell ends with the command (<c>/c</c>), so the window closes when the agent exits; Windows Terminal keeps it open
    /// when the command fails, so an error can still be read.
    /// </summary>
    public static void RunInTerminal(string commandLine, string? cwd, string title)
    {
        AllowSetForegroundWindow(ASFW_ANY);
        var directory = cwd is not null && Directory.Exists(cwd) ? cwd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hasTerminal = File.Exists(WindowsTerminal);
        var start = new ProcessStartInfo(hasTerminal ? WindowsTerminal : "cmd.exe") { UseShellExecute = false, WorkingDirectory = directory };
        var arguments = hasTerminal
            ? new[] { "-w", "new", "new-tab", "--title", title, "-d", directory, "cmd", "/c", commandLine }
            : ["/c", commandLine];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var name in start.Environment.Keys.Where(IsSessionVariable).ToList())
        {
            start.Environment.Remove(name);
        }

        Process.Start(start);
    }

    /// <summary>
    /// Ends what a script's shell is running, found by the script's path on the shell's command line, so it can only ever be that one
    /// shell's. The window is never touched: a terminal process hosts every agent's window, so the script's clean exit closes this one.
    /// </summary>
    public static bool EndWhatScriptRuns(string scriptPath)
    {
        var processes = ProcessTable.Capture();
        var shell = processes.Named("cmd.exe").FirstOrDefault(entry => processes.CommandLine(entry.Pid)?.Contains(scriptPath, StringComparison.OrdinalIgnoreCase) == true);
        if (shell is null)
        {
            return false;
        }

        var hasEnded = false;
        foreach (var child in processes.All.Where(entry => entry.ParentPid == shell.Pid && !CONSOLE_HOSTS.Contains(entry.Exe)))
        {
            try
            {
                using var process = Process.GetProcessById(child.Pid);
                process.Kill(entireProcessTree: true);
                hasEnded = true;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Diagnostics.AppLog.Error("accounts", $"could not end the sign-in's {child.Exe}", exception);
            }
        }

        return hasEnded;
    }

    /// <summary>Found the same way as <see cref="EndWhatScriptRuns"/>: a shell holding the script's path on its command line. A sign-in's window closed by hand leaves nothing else to see.</summary>
    public static bool IsScriptRunning(string scriptPath)
    {
        var processes = ProcessTable.Capture();
        return processes.Named("cmd.exe").Any(entry => processes.CommandLine(entry.Pid)?.Contains(scriptPath, StringComparison.OrdinalIgnoreCase) == true);
    }

    public static void OpenFolder(string path)
    {
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", Quote(path)) { UseShellExecute = true });
        }
    }

    public static void RevealFile(string path)
    {
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select," + Quote(path)) { UseShellExecute = true });
        }
    }

    private const int ASFW_ANY = -1;

    /// <summary>
    /// The manager is the foreground app when the user clicks; this lets the terminal it starts take the foreground, so
    /// the new window comes up in front instead of flashing behind.
    /// </summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private static string Quote(string path)
    {
        return "\"" + path + "\"";
    }
}
