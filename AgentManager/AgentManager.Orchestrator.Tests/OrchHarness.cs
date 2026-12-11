using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// The helpers of orch_test.py, the Python orchestrator's test file these tests replaced (a comment naming orch_test.py or orch.py means
/// that original): reset, proc, kill, run_hook, bash, post, cli, denied, active, status_feed.
/// </summary>
internal sealed class OrchHarness : IDisposable
{
    public const string BUILD = "\"C:/UE/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"C:/x/MyGame.uproject\" -waitmutex";

    private readonly string _root = Directory.CreateTempSubdirectory("orch_test_").FullName;

    public OrchHarness()
    {
        Env = new FakeEnvironment();
        Project = Path.Combine(_root, "MyGame");
        Directory.CreateDirectory(Project);
        Reset();
    }

    public FakeEnvironment Env { get; }

    public string Project { get; }

    public OrchPaths Paths { get; private set; } = null!;

    public Orchestrator Orch { get; private set; } = null!;

    public void Reset()
    {
        var state = Path.Combine(_root, "state_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(state);
        Paths = new OrchPaths(Project, state, Path.Combine(_root, "claude-sessions"), Path.Combine(_root, "ubt"), OrchProject.Find(Project, Env.GetEnv));
        Orch = new Orchestrator(Env, Paths);
        Env.Procs.Clear();
        Env.Killed.Clear();
        Env.Proc(1, 0, "explorer.exe");
        foreach (var pid in new[] { 100, 200, 300 })
        {
            Env.Proc(pid, 1, "claude.exe");
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    public static string Owner(int pid)
    {
        return "claude:" + pid + ":" + pid * 10;
    }

    public void Advance(double seconds)
    {
        Env.Clock += seconds;
    }

    public void AsAgent(int? pid)
    {
        Env.Current = pid;
    }

    public PyDict? RunHook(int pid, string @event, PyDict payload)
    {
        AsAgent(pid);
        Env.Stdout.Take();
        Orch.hook(@event, payload);
        var output = Env.Stdout.Take();
        return output.Length > 0 ? (PyDict)PyJson.Loads(output)! : null;
    }

    public PyDict? Bash(int pid, string command, PyDict? extra = null)
    {
        var input = new PyDict { ["command"] = command };
        if (extra is not null)
        {
            input.Update(extra);
        }
        return RunHook(pid, "PreToolUse", new PyDict { ["tool_name"] = "Bash", ["tool_input"] = input, ["session_id"] = "s" + pid });
    }

    public PyDict? Post(int pid, string tool = "Bash", PyDict? toolInput = null, PyDict? toolResponse = null)
    {
        return RunHook(pid, "PostToolUse", new PyDict
        {
            ["tool_name"] = tool, ["tool_input"] = toolInput ?? new PyDict(), ["tool_response"] = toolResponse ?? new PyDict(), ["session_id"] = "s" + pid,
        });
    }

    public (int Code, string Out) Cli(int? pid, params string[] argv)
    {
        AsAgent(pid);
        Env.Stdout.Take();
        Env.Stderr.Take();
        int code;
        var tail = "";
        try
        {
            code = Orch.main(argv);
        }
        catch (OrchExit exit)
        {
            code = exit.Code;
            tail = exit.Message;
        }
        return (code, Env.Stdout.Take() + Env.Stderr.Take() + tail);
    }

    public static bool Denied(PyDict? result)
    {
        return result?.Get("hookSpecificOutput") is PyDict output && PyValue.PyEquals(output.Get("permissionDecision"), "deny");
    }

    public static string Reason(PyDict? result)
    {
        return Denied(result) ? (string)((PyDict)result!["hookSpecificOutput"]!)["permissionDecisionReason"]! : "";
    }

    public static string Dump(PyDict? result)
    {
        return PyJson.Dumps(result);
    }

    public List<DbRow> Active(string? kind = null)
    {
        using var db = Orch.connect();
        return Orchestrator.active_grants(db).Where(g => kind is null || g.Str("kind") == kind).ToList();
    }

    public PyDict StatusFeed()
    {
        return (PyDict)PyJson.Loads(File.ReadAllText(Paths.StatusPath))!;
    }

    public void Tick()
    {
        using var db = Orch.connect();
        Orch.tick(db, null, true);
    }
}
