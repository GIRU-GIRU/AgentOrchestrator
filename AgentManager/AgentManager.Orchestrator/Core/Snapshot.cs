namespace AgentManager.Orchestrator.Core;

/// <summary>The process table at one moment. Start ticks and command lines are read on first use and cached.</summary>
public sealed class Snapshot
{
    public static readonly string[] TOOL_SHELLS = ["bash.exe", "sh.exe", "cmd.exe", "powershell.exe", "pwsh.exe"];

    private readonly Dictionary<int, Proc> _procs = [];
    private readonly List<int> _order = [];
    private readonly Dictionary<int, List<Proc>> _children = [];
    private readonly Func<int, long> _readStart;
    private readonly Func<int, string> _readCmd;

    public Snapshot(IEnumerable<Proc> procs, Func<int, long>? readStart = null, Func<int, string>? readCmd = null)
    {
        _readStart = readStart ?? (_ => 0);
        _readCmd = readCmd ?? (_ => "");
        foreach (var p in procs)
        {
            if (!_procs.ContainsKey(p.Pid))
            {
                _order.Add(p.Pid);
            }
            _procs[p.Pid] = p;
            if (!_children.TryGetValue(p.Ppid, out var list))
            {
                list = [];
                _children[p.Ppid] = list;
            }
            list.Add(p);
        }
    }

    public static Snapshot Empty => new([]);

    public IEnumerable<Proc> Procs => _order.Select(pid => _procs[pid]);

    public Proc? Get(int pid)
    {
        return _procs.GetValueOrDefault(pid);
    }

    public bool Contains(int pid)
    {
        return _procs.ContainsKey(pid);
    }

    public long Start(int pid)
    {
        if (!_procs.TryGetValue(pid, out var p))
        {
            return 0;
        }
        p.Start ??= _readStart(pid);
        return p.Start.Value;
    }

    public string Cmd(int pid)
    {
        if (!_procs.TryGetValue(pid, out var p))
        {
            return "";
        }
        p.Cmd ??= _readCmd(pid);
        return p.Cmd;
    }

    public bool Alive(long pid, long ticks)
    {
        if (pid is < int.MinValue or > int.MaxValue || !_procs.ContainsKey((int)pid))
        {
            return false;
        }
        return ticks == 0 || Start((int)pid) == ticks;
    }

    public List<Proc> Ancestors(int pid)
    {
        var chain = new List<Proc>();
        var seen = new HashSet<int>();
        var cur = Get(pid);
        while (cur is not null && !seen.Contains(cur.Pid) && chain.Count < 32)
        {
            seen.Add(cur.Pid);
            chain.Add(cur);
            var parent = Get(cur.Ppid);
            // A reused parent PID younger than its child is not the real parent.
            if (parent is not null && Start(parent.Pid) != 0 && Start(cur.Pid) != 0 && Start(parent.Pid) > Start(cur.Pid))
            {
                break;
            }
            cur = parent;
        }
        return chain;
    }

    public List<Proc> ToolShells(long pid)
    {
        if (pid is < int.MinValue or > int.MaxValue || !_children.TryGetValue((int)pid, out var list))
        {
            return [];
        }
        return list.Where(c => TOOL_SHELLS.Contains(c.Name)).ToList();
    }
}
