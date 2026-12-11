using System.Net;
using System.Net.Sockets;
using AgentManager.Orchestrator.Native;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// editor_exec (orch.py 851-893) over UE's remote execution protocol (the engine's remote_execution.py), against a fake editor
/// node on 127.0.0.1 with a multicast port and command port the OS handed out, never the editor's 6766 / 6776 / 6786.
/// The expected datagrams are what remote_execution.py's json.dumps(..., ensure_ascii=False) writes.
/// </summary>
public sealed class EditorProtocolTests : IDisposable
{
    private static readonly IPAddress GROUP = IPAddress.Parse("239.255.77.17");

    private static readonly TimeSpan HANG_GUARD = TimeSpan.FromSeconds(40);

    private readonly IPEndPoint _group = new(GROUP, FreePort(SocketType.Dgram, ProtocolType.Udp));

    private readonly int _commandPort = FreePort(SocketType.Stream, ProtocolType.Tcp);

    private readonly string _project = Path.Combine(Path.GetTempPath(), "orch_rex_" + Guid.NewGuid().ToString("N")[..8], "MyGame");

    private FakeEditorNode? _node;

    public void Dispose()
    {
        _node?.Dispose();
    }

    [Fact]
    public void RunsTheCodeOnThisProjectsEditorAndJoinsItsOutputLines()
    {
        var node = Node(_project.ToLowerInvariant().Replace('\\', '/') + "/");
        var code = "print('ORCH_PIE=%d' % 1)\n# caf" + (char)0xe9;

        Assert.Equal("ORCH_PIE=1\nsecond", Run(code));

        var heard = node.Heard.ToList();
        var ping = heard.First(t => t.Contains("\"ping\"", StringComparison.Ordinal));
        var client = PyValue.ToStr(PyValue.AsDict(PyJson.Loads(ping))["source"]);
        Assert.Equal("{\"version\": 1, \"magic\": \"ue_py\", \"type\": \"ping\", \"source\": \"" + client + "\"}", ping);
        Assert.Contains("{\"version\": 1, \"magic\": \"ue_py\", \"type\": \"open_connection\", \"source\": \"" + client + "\", \"dest\": \"" + node.NodeId
            + "\", \"data\": {\"command_ip\": \"127.0.0.1\", \"command_port\": " + _commandPort + "}}", heard);
        Assert.Equal("{\"version\": 1, \"magic\": \"ue_py\", \"type\": \"command\", \"source\": \"" + client + "\", \"dest\": \"" + node.NodeId
            + "\", \"data\": {\"command\": \"print('ORCH_PIE=%d' % 1)\\n# caf" + (char)0xe9 + "\", \"unattended\": true, \"exec_mode\": \"ExecuteFile\"}}", node.Commands.Single());
        Assert.True(SpinWait.SpinUntil(() => node.Heard.Any(t => t.Contains("close_connection", StringComparison.Ordinal)), TimeSpan.FromSeconds(5)));
        Assert.Contains("{\"version\": 1, \"magic\": \"ue_py\", \"type\": \"close_connection\", \"source\": \"" + client + "\", \"dest\": \"" + node.NodeId + "\"}", node.Heard);
        Assert.All(heard.Where(t => t.Contains("\"ping\"", StringComparison.Ordinal)), t => Assert.Equal(ping, t));
    }

    [Fact]
    public void AnEditorOfAnotherProjectIsNotAsked()
    {
        var node = Node(Path.Combine(Path.GetDirectoryName(_project)!, "Other"));
        Assert.Null(Run("print(1)", 0.8));
        Assert.NotEmpty(node.Heard);
        Assert.DoesNotContain(node.Heard, t => t.Contains("open_connection", StringComparison.Ordinal));
        Assert.Empty(node.Commands);
    }

    [Fact]
    public void NoEditorIsNoAnswer()
    {
        Assert.Null(Run("print(1)", 0.5));
    }

    [Fact]
    public void AResultWithoutOutputIsEmptyText()
    {
        var node = Node(_project);
        node.Reply = (command, client) => node.Message("command_result", client, new PyDict { ["success"] = true, ["result"] = "None" });
        Assert.Equal("", Run("print(1)"));
    }

    [Fact]
    public void AnEditorThatHangsUpOrAnswersWithTheWrongTypeIsNoAnswer()
    {
        var node = Node(_project);
        node.Reply = (_, _) => null;
        Assert.Null(Run("print(1)"));
        node.Reply = (_, client) => node.Message("pong", client, new PyDict { ["output"] = new List<object?>() });
        Assert.Null(Run("print(1)"));
    }

    [Fact]
    public void AResultWithoutDataIsNoAnswer()
    {
        var node = Node(_project);
        node.Reply = (_, client) => node.Message("command_result", client);
        Assert.Null(Run("print(1)"));
    }

    [Fact]
    public void AnOutputEntryThatIsNotTextIsNoAnswer()
    {
        var node = Node(_project);
        node.Reply = (_, client) => node.Message("command_result", client, new PyDict
        {
            ["success"] = true, ["output"] = new List<object?> { new PyDict { ["type"] = "Info", ["output"] = null } },
        });
        Assert.Null(Run("print(1)"));
        node.Reply = (_, client) => node.Message("command_result", client, new PyDict
        {
            ["success"] = true, ["output"] = new List<object?> { new PyDict { ["type"] = "Info", ["output"] = 5L } },
        });
        Assert.Null(Run("print(1)"));
    }

    private FakeEditorNode Node(string projectRoot)
    {
        _node = new FakeEditorNode(_group, projectRoot);
        return _node;
    }

    /// <summary>Run blocks without a timeout on the command reply, like remote_execution.py; the guard hangs the fake up instead of the test.</summary>
    private string? Run(string code, double timeout = 2.5)
    {
        using var connection = new EditorRemoteExecution(_group, IPAddress.Loopback, new IPEndPoint(IPAddress.Loopback, _commandPort));
        var run = Task.Run(() => connection.Run(code, _project, timeout));
        if (!run.Wait(HANG_GUARD))
        {
            _node?.Dispose();
            _node = null;
            run.Wait(HANG_GUARD);
            Assert.Fail("the command never returned");
        }
        return run.Result;
    }

    private static int FreePort(SocketType type, ProtocolType protocol)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, type, protocol);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
