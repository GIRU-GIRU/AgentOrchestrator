using AgentManager.Orchestrator.Core;

namespace AgentManager.Orchestrator.Tests;

/// <summary>What orch_test.py monkeypatches: the clock, sleep, kill_tree, human idle, the process table and the agent lookup.</summary>
internal sealed class FakeEnvironment : OrchEnvironment
{
    public const int OWN_PID = 99999;

    private double _slept;

    public double Clock { get; set; } = 1_900_000_000.0;

    public OrderedDictionary<int, Proc> Procs { get; } = [];

    public int? Current { get; set; }

    public List<int> Killed { get; } = [];

    public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase) { ["ORCH_NO_DAEMON"] = "1", ["ORCH_UPROJECT"] = "MyGame.uproject" };

    public CapturedOutput Stdout { get; } = new();

    public CapturedOutput Stderr { get; } = new();

    public byte[] Stdin { get; set; } = [];

    public double Idle { get; set; }

    public Func<string, string?>? Editor { get; set; }

    public List<string> EditorCalls { get; } = [];

    public List<(IReadOnlyList<string> Args, string Cwd, uint Flags, string? Output)> Launches { get; } = [];

    /// <summary>How many of the next launches fail the way Popen raises OSError; each attempt is still recorded.</summary>
    public int FailingLaunches { get; set; }

    public HashSet<string> Mutexes { get; } = [];

    public string Exe { get; set; } = @"C:\fake\orch.exe";

    public double? ExeTime { get; set; } = 1;

    public string? Claude { get; set; }

    public override OrchOutput Out => Stdout;

    public override OrchOutput Err => Stderr;

    public override int CurrentPid => OWN_PID;

    public override string ExecutablePath => Exe;

    public override double Now()
    {
        return Clock;
    }

    /// <summary>Runs after every sleep with the seconds slept since it was set: what happens in the world while a command waits.</summary>
    public Action<double>? DuringSleep { get; set; }

    public override void Sleep(double seconds)
    {
        Clock += seconds;
        _slept += seconds;
        DuringSleep?.Invoke(_slept);
    }

    public void ResetSleep()
    {
        _slept = 0;
    }

    public void Proc(int pid, int ppid, string name, long? start = null, string cmd = "")
    {
        Procs[pid] = new Proc(pid, ppid, name, start is null or 0 ? pid * 10L : start, cmd);
    }

    public void Kill(int pid)
    {
        Procs.Remove(pid);
    }

    /// <summary>How many of the next snapshots fail with a SQLite error, the way any statement of a pass can.</summary>
    public int LockedSnapshots { get; set; }

    public int SnapshotErrorCode { get; set; } = 5;

    public override Snapshot TakeSnapshot()
    {
        if (LockedSnapshots > 0)
        {
            LockedSnapshots--;
            throw new Microsoft.Data.Sqlite.SqliteException("SQLite Error " + SnapshotErrorCode + ": 'database is locked'.", SnapshotErrorCode);
        }
        return new Snapshot(Procs.Values.Select(p => new Proc(p.Pid, p.Ppid, p.Name, p.Start, p.Cmd)).ToList());
    }

    public override (string? Kind, Proc? Proc) FindAgentProcess(Snapshot snap, int? pid = null)
    {
        var p = Current is null ? null : snap.Get(Current.Value);
        return p is null ? (null, null) : ("claude", p);
    }

    public override double HumanIdleSeconds()
    {
        return Idle;
    }

    public HashSet<int> HungWindows { get; } = [];

    public override HashSet<int> HungWindowPids()
    {
        return [.. HungWindows];
    }

    public override void KillTree(int pid)
    {
        Killed.Add(pid);
    }

    public override string? EditorExec(string code, OrchProject project)
    {
        EditorCalls.Add(code);
        return Editor?.Invoke(code);
    }

    public override string? GetEnv(string name)
    {
        return Vars.GetValueOrDefault(name);
    }

    public override void StartDetached(IReadOnlyList<string> args, string cwd, uint creationFlags, string? outputPath)
    {
        Launches.Add((args, cwd, creationFlags, outputPath));
        if (FailingLaunches > 0)
        {
            FailingLaunches--;
            throw new IOException("the process could not be created");
        }
    }

    public override bool CreateNamedMutex(string name)
    {
        return Mutexes.Add(name);
    }

    public override string? FindClaudeCli()
    {
        return Claude;
    }

    /// <summary>Per-path file times; any other path reads as ExeTime.</summary>
    public Dictionary<string, double?> FileTimes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override double? FileModifiedTime(string path)
    {
        return FileTimes.TryGetValue(path, out var time) ? time : ExeTime;
    }

    public override byte[] ReadStdin()
    {
        return Stdin;
    }
}
