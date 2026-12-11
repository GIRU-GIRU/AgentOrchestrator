using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Native;

namespace AgentManager.Orchestrator;

/// <summary>
/// Everything orch.py takes from the machine. The tests override exactly what orch_test.py monkeypatches
/// (clock, sleep, snapshot, the agent lookup, kill_tree, human idle) plus what the C# side adds (pid, env, launches).
/// </summary>
public class OrchEnvironment
{
    private OrchOutput? _out;
    private OrchOutput? _err;

    public virtual OrchOutput Out => _out ??= PyStdio.Stdout(this);

    public virtual OrchOutput Err => _err ??= PyStdio.Stderr(this);

    public virtual int CurrentPid => Environment.ProcessId;

    public virtual string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "orch.exe");

    public virtual double Now()
    {
        return (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 1e7;
    }

    public virtual void Sleep(double seconds)
    {
        if (seconds > 0)
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
        }
    }

    public virtual Snapshot TakeSnapshot()
    {
        return new Snapshot(ProcessTable.List(), ProcessTable.StartTicks, ProcessTable.CommandLine);
    }

    public virtual (string? Kind, Proc? Proc) FindAgentProcess(Snapshot snap, int? pid = null)
    {
        foreach (var p in snap.Ancestors(pid is null or 0 ? CurrentPid : pid.Value))
        {
            if (p.Name is "claude.exe" or "claude")
            {
                return ("claude", p);
            }
            if (p.Name.StartsWith("codex", StringComparison.Ordinal))
            {
                return ("codex", p);
            }
            if (p.Name == "node.exe" && snap.Cmd(p.Pid).ToLowerInvariant().Contains("codex", StringComparison.Ordinal))
            {
                return ("codex", p);
            }
        }
        return (null, null);
    }

    public virtual double HumanIdleSeconds()
    {
        return Win32.HumanIdleSeconds();
    }

    /// <summary>Processes with a visible window Windows reports as not answering.</summary>
    public virtual HashSet<int> HungWindowPids()
    {
        return Win32.HungWindowPids();
    }

    /// <summary>ORCH_SANDBOX, as orch.py's SANDBOX: kill nothing, ask no editor, start no daemon, resurrect nothing, no engine check.</summary>
    public virtual bool IsSandbox => !string.IsNullOrEmpty(GetEnv("ORCH_SANDBOX"));

    /// <summary>
    /// ORCH_SHADOW (not in orch.py): this run is the shadow beside orch.py, on a copy of the state, and orch.py acts on
    /// the machine. Kills and launches then succeed without doing anything, so the shadow's answer still matches.
    /// </summary>
    public virtual bool IsShadow => !string.IsNullOrEmpty(GetEnv("ORCH_SHADOW"));

    public virtual void KillTree(int pid)
    {
        if (IsSandbox || IsShadow)
        {
            return;
        }

        Launcher.RunTaskkill(pid);
    }

    /// <summary>
    /// Runs code in this project's editor over UE's remote execution; null when no editor answered. ORCH_SANDBOX, and
    /// ORCH_NO_EDITOR (not in orch.py), make every call null, as an editor that never answers, so a parity or shadow run never
    /// reaches the user's editor.
    /// </summary>
    public virtual string? EditorExec(string code, OrchProject project)
    {
        if (IsSandbox || !string.IsNullOrEmpty(GetEnv("ORCH_NO_EDITOR")))
        {
            return null;
        }
        return EditorRemoteExecution.Exec(code, project.Root, project.EngineRoots(GetEnv));
    }

    public virtual string? GetEnv(string name)
    {
        return Environment.GetEnvironmentVariable(name);
    }

    /// <summary>subprocess.Popen with creationflags: throws IOException when the process could not be created.</summary>
    public virtual void StartDetached(IReadOnlyList<string> args, string cwd, uint creationFlags, string? outputPath)
    {
        if (IsShadow)
        {
            return;
        }

        Launcher.StartDetached(args, cwd, creationFlags, outputPath);
    }

    /// <summary>CreateMutexW; false when the mutex already existed (ERROR_ALREADY_EXISTS). The handle stays open for the process.</summary>
    public virtual bool CreateNamedMutex(string name)
    {
        return Win32.CreateNamedMutex(name);
    }

    public virtual string? FindClaudeCli()
    {
        return Launcher.FindClaudeCli();
    }

    public virtual double? FileModifiedTime(string path)
    {
        try
        {
            return File.Exists(path) ? (File.GetLastWriteTimeUtc(path).Ticks - DateTime.UnixEpoch.Ticks) / 1e7 : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public virtual byte[] ReadStdin()
    {
        using var stdin = Console.OpenStandardInput();
        using var buffer = new MemoryStream();
        stdin.CopyTo(buffer);
        return buffer.ToArray();
    }
}
