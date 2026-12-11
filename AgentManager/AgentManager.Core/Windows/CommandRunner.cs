using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentManager.Core.Windows;

public sealed record CommandResult(int ExitCode, string Output)
{
    public const int NOT_STARTED = -1;

    public const int TIMED_OUT = -2;

    public bool IsDone => ExitCode == 0;
}

public static class CommandRunner
{
    /// <summary>
    /// Through cmd, because the command may be a <c>.cmd</c> on PATH, and with no window. A command still running at its timeout is left to
    /// finish and reported: it may be the Codex daemon's restart, and killing that would leave no daemon at all.
    /// </summary>
    /// <param name="environment">Set on top of the manager's own, after the agent session variables are taken out.</param>
    public static CommandResult Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (cwd is not null)
        {
            start.WorkingDirectory = cwd;
        }

        foreach (var argument in new[] { "/d", "/c", command }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var name in start.Environment.Keys.Where(Launcher.IsSessionVariable).ToList())
        {
            start.Environment.Remove(name);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        try
        {
            var output = new StringBuilder();
            using var process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, line) => Append(output, line.Data);
            process.ErrorDataReceived += (_, line) => Append(output, line.Data);
            process.Start();
            // A WPF process has no console input handle for Python to pass on to its children.
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(timeout))
            {
                return new CommandResult(CommandResult.TIMED_OUT, $"still running after {timeout.TotalSeconds:0} s");
            }

            lock (output)
            {
                return new CommandResult(process.ExitCode, output.ToString());
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return new CommandResult(CommandResult.NOT_STARTED, exception.Message);
        }
    }

    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.AppendLine(line);
        }
    }
}
