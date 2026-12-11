using System.Text;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// run_hook (orch.py 2349-2364): the payload from --payload-file or stdin (UTF-8, bad bytes replaced), and the error path: an
/// orch.db that cannot be opened makes hook() throw, a lane command is then denied with the internal-error text, everything
/// else is allowed, and each failure is journalled. Expected outputs are orch.py's for the same input.
/// </summary>
public sealed class RunHookTests : IDisposable
{
    private readonly OrchHarness h = new();

    private readonly Orchestrator broken;

    public RunHookTests()
    {
        var state = Path.Combine(h.Paths.StateDir, "broken");
        Directory.CreateDirectory(Path.Combine(state, "orch.db"));
        broken = new Orchestrator(h.Env, new OrchPaths(h.Project, state, h.Paths.ClaudeSessionsDir));
        h.AsAgent(100);
    }

    public void Dispose()
    {
        h.Dispose();
    }

    public static TheoryData<string, string> StdinCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (hex, sessionId) in PythonGoldens.STDIN)
        {
            data.Add(hex, sessionId);
        }
        return data;
    }

    [Fact]
    public void ALaneCommandFailsClosedAndTheRestFailOpen()
    {
        var payloadPath = Path.Combine(h.Paths.StateDir, "payload.json");
        foreach (var (@event, command, code, output) in PythonGoldens.HOOK_ERROR)
        {
            File.WriteAllText(payloadPath, PyJson.Dumps(new PyDict { ["tool_name"] = "Bash", ["tool_input"] = new PyDict { ["command"] = command }, ["session_id"] = "s100" }));
            h.Env.Stdout.Take();

            Assert.Equal(code, broken.run_hook(@event, payloadPath));
            Assert.Equal(output, h.Env.Stdout.Take());
        }
        Assert.Equal(PythonGoldens.HOOK_ERROR_JOURNAL, File.ReadAllLines(broken.Paths.EventsPath));
    }

    [Fact]
    public void ThePayloadCanComeOnStdin()
    {
        var (_, lane, _, denied) = PythonGoldens.HOOK_ERROR[0];
        h.Env.Stdin = Encoding.UTF8.GetBytes(PyJson.Dumps(new PyDict { ["tool_name"] = "Bash", ["tool_input"] = new PyDict { ["command"] = lane }, ["session_id"] = "s100" }));
        h.Env.Stdout.Take();
        Assert.Equal(0, broken.run_hook("PreToolUse", null));
        Assert.Equal(denied, h.Env.Stdout.Take());
    }

    [Fact]
    public void AnUnreadablePayloadIsAnEmptyOneAndIsAllowed()
    {
        h.Env.Stdin = Encoding.UTF8.GetBytes("{not json");
        h.Env.Stdout.Take();
        Assert.Equal(0, broken.run_hook("PreToolUse", null));
        Assert.Equal("", h.Env.Stdout.Take());
        Assert.Equal(0, broken.run_hook("PreToolUse", Path.Combine(h.Paths.StateDir, "missing.json")));
        Assert.Equal("", h.Env.Stdout.Take());
    }

    [Theory]
    [MemberData(nameof(StdinCases))]
    public void BadBytesOnStdinAreReplacedLikePython(string hex, string sessionId)
    {
        var body = Encoding.ASCII.GetBytes("{\"tool_name\": \"Read\", \"tool_input\": {}, \"session_id\": \"s").Concat(Convert.FromHexString(hex))
            .Concat(Encoding.ASCII.GetBytes("\"}")).ToArray();
        h.Env.Stdin = body;
        Assert.Equal(0, h.Orch.run_hook("PostToolUse", null));
        using var db = h.Orch.connect();
        Assert.Equal(sessionId, db.QueryOne("SELECT session_id FROM owners")!.Str("session_id"));
    }
}
