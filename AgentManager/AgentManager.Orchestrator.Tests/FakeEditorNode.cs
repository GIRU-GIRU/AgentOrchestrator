using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// An editor's side of UE's Python remote execution, on a multicast group and port of the test's choosing bound to 127.0.0.1:
/// it answers pings with a pong naming its project, connects back when asked, and answers the one command with Reply.
/// What it heard is kept as the exact text that crossed the wire.
/// </summary>
internal sealed class FakeEditorNode : IDisposable
{
    private readonly Socket _udp;
    private readonly IPEndPoint _group;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private Socket? _command;

    public FakeEditorNode(IPEndPoint group, string projectRoot)
    {
        _group = group;
        ProjectRoot = projectRoot;
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Bind(new IPEndPoint(IPAddress.Loopback, group.Port));
        _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 0);
        _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.Loopback.GetAddressBytes());
        _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group.Address, IPAddress.Loopback));
        _udp.ReceiveTimeout = 100;
        Reply = Result("ORCH_PIE=1", "second");
        _thread = new Thread(Listen) { IsBackground = true, Name = "fake editor node" };
        _thread.Start();
    }

    public string NodeId { get; } = Guid.NewGuid().ToString("D");

    public string ProjectRoot { get; }

    /// <summary>The reply to a command (its parsed message and the client's node id), as the bytes to send; null hangs up without one.</summary>
    public Func<PyDict, string, byte[]?> Reply { get; set; }

    public ConcurrentQueue<string> Heard { get; } = new();

    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>A command_result like the editor's: the command's printed lines as its output entries.</summary>
    public Func<PyDict, string, byte[]?> Result(params string[] lines)
    {
        return (command, client) => Message("command_result", client, new PyDict
        {
            ["success"] = true, ["command"] = ((PyDict)command["data"]!)["command"], ["result"] = "None",
            ["output"] = lines.Select(line => (object?)new PyDict { ["type"] = "Info", ["output"] = line }).ToList(),
        });
    }

    public byte[] Message(string type, string dest, PyDict? data = null)
    {
        return Message(type, NodeId, dest, data);
    }

    private static byte[] Message(string type, string source, string dest, PyDict? data)
    {
        var json = new PyDict { ["version"] = 1L, ["magic"] = "ue_py", ["type"] = type, ["source"] = source, ["dest"] = dest };
        if (data is not null)
        {
            json["data"] = data;
        }
        return Encoding.UTF8.GetBytes(PyJson.Dumps(json, ensureAscii: false));
    }

    public void Dispose()
    {
        _running = false;
        _command?.Dispose();
        _thread.Join();
        _udp.Dispose();
    }

    private void Listen()
    {
        var buffer = new byte[65536];
        while (_running)
        {
            int n;
            try
            {
                n = _udp.Receive(buffer);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.TimedOut)
            {
                continue;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                return;
            }
            var text = Encoding.UTF8.GetString(buffer, 0, n);
            var message = PyValue.AsDict(PyJson.Loads(text));
            var source = PyValue.ToStr(message["source"]);
            if (source == NodeId)
            {
                continue;
            }
            Heard.Enqueue(text);
            var toMe = PyValue.PyEquals(message.Get("dest"), NodeId);
            switch (message["type"])
            {
                case "ping":
                    _udp.SendTo(Message("pong", source, new PyDict { ["user"] = "tester", ["engine_version"] = "5.8.0", ["project_root"] = ProjectRoot }), _group);
                    break;
                case "open_connection" when toMe:
                    var data = (PyDict)message["data"]!;
                    Serve(source, PyValue.ToStr(data["command_ip"]), (int)PyValue.ToInt(data["command_port"]));
                    break;
                case "close_connection" when toMe:
                    _command?.Dispose();
                    _command = null;
                    break;
            }
        }
    }

    private void Serve(string client, string ip, int port)
    {
        _command?.Dispose();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
        _command = socket;
        try
        {
            socket.Connect(IPAddress.Parse(ip), port);
            var buffer = new byte[65536];
            var n = socket.Receive(buffer);
            var text = Encoding.UTF8.GetString(buffer, 0, n);
            Commands.Enqueue(text);
            var reply = Reply(PyValue.AsDict(PyJson.Loads(text)), client);
            if (reply is null)
            {
                socket.Shutdown(SocketShutdown.Both);
                return;
            }
            socket.Send(reply);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
        }
    }
}
