using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Native;

/// <summary>
/// UE's Python remote execution (PythonScriptPlugin's remote_execution.py) as orch.py's editor_exec drives it: UDP multicast
/// discovery bound to 127.0.0.1, a private TCP command endpoint the editor connects back to, one ExecuteFile command.
/// Like the Python, the command's reply is read with no timeout, so a hung editor blocks the caller.
/// </summary>
public sealed class EditorRemoteExecution : IDisposable
{
    public const string MODE_EXEC_FILE = "ExecuteFile";

    private const int PROTOCOL_VERSION = 1;
    private const string PROTOCOL_MAGIC = "ue_py";
    private const double NODE_PING_SECONDS = 1;
    private const double NODE_TIMEOUT_SECONDS = 5;
    private const int RECEIVE_BUFFER_SIZE = 8192;

    private readonly IPEndPoint _group;
    private readonly IPAddress _bindAddress;
    private readonly IPEndPoint _commandEndpoint;
    private readonly string _nodeId = Guid.NewGuid().ToString("D");
    private readonly Dictionary<string, (PyDict Data, double LastPong)> _nodes = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private Socket? _broadcast;
    private Thread? _listener;
    private volatile bool _running;
    private double? _lastPing;
    private Socket? _commandListen;
    private Socket? _commandChannel;
    private string? _remoteNodeId;

    public EditorRemoteExecution(IPEndPoint group, IPAddress bindAddress, IPEndPoint commandEndpoint)
    {
        _group = group;
        _bindAddress = bindAddress;
        _commandEndpoint = commandEndpoint;
    }

    /// <summary>editor_exec: the output text of the command, or null when no editor of this project answered or anything failed.</summary>
    public static string? Exec(string code, string project, IEnumerable<string> engineRoots, double timeout = 2.5)
    {
        var plugin = false;
        foreach (var root in engineRoots)
        {
            var candidate = PyPath.Join(root, "Engine", "Plugins", "Experimental", "PythonScriptPlugin", "Content", "Python");
            if (File.Exists(PyPath.Join(candidate, "remote_execution.py")))
            {
                plugin = true;
                break;
            }
        }
        if (!plugin)
        {
            return null;
        }
        using var connection = new EditorRemoteExecution(new IPEndPoint(IPAddress.Parse("239.0.0.1"), 6766), IPAddress.Loopback,
            new IPEndPoint(IPAddress.Loopback, Orchestrator.PROBE_COMMAND_PORT));
        return connection.Run(code, project, timeout);
    }

    public string? Run(string code, string project, double timeout)
    {
        try
        {
            Start();
            var deadline = RealNow() + timeout;
            PyDict? node = null;
            var target = PyPath.NormCase(project).TrimEnd('\\', '/');
            while (RealNow() < deadline && node is null)
            {
                foreach (var n in RemoteNodes())
                {
                    var root = PyPath.NormCase(PyPath.AbsPath(PyValue.ToStr(PyValue.Or(n.Get("project_root"), "")))).TrimEnd('\\', '/');
                    if (root == target)
                    {
                        node = n;
                    }
                }
                if (node is null)
                {
                    Thread.Sleep(200);
                }
            }
            if (node is null)
            {
                return null;
            }
            OpenCommandConnection(PyValue.ToStr(node["node_id"]));
            // orch.py: '\n'.join(o.get('output', '') for o in result.get('output') or []). A reply without data, an entry that is
            // not a dict, or an output that is not text raises there, and editor_exec's except turns that into None.
            var result = RunCommand(code, true, MODE_EXEC_FILE);
            if (result is null)
            {
                return null;
            }

            if (PyValue.Or(result.Get("output"), new List<object?>()) is not List<object?> outputs)
            {
                return null;
            }

            var lines = new List<string>();
            foreach (var entry in outputs)
            {
                if (entry is not PyDict dict || dict.Get("output", "") is not string line)
                {
                    return null;
                }

                lines.Add(line);
            }

            return string.Join('\n', lines);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            try
            {
                Stop();
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or InvalidOperationException or PyException)
            {
            }
        }
    }

    public void Dispose()
    {
        _commandChannel?.Dispose();
        _commandListen?.Dispose();
        _broadcast?.Dispose();
    }

    private static double RealNow()
    {
        return (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 1e7;
    }

    public List<PyDict> RemoteNodes()
    {
        lock (_lock)
        {
            return _nodes.Select(pair =>
            {
                var data = pair.Value.Data.Copy();
                data["node_id"] = pair.Key;
                return data;
            }).ToList();
        }
    }

    public void Start()
    {
        _running = true;
        _lastPing = null;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(_bindAddress, _group.Port));
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 0);
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, _bindAddress.GetAddressBytes());
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(_group.Address, _bindAddress));
        socket.ReceiveTimeout = 100;
        _broadcast = socket;
        _listener = new Thread(ListenLoop) { IsBackground = true, Name = "orch remote execution discovery" };
        _listener.Start();
    }

    public void Stop()
    {
        CloseCommandConnection();
        if (_broadcast is not null)
        {
            _running = false;
            _listener?.Join();
            _broadcast.Dispose();
            _broadcast = null;
        }
        lock (_lock)
        {
            _nodes.Clear();
        }
    }

    private void ListenLoop()
    {
        var buffer = new byte[RECEIVE_BUFFER_SIZE];
        while (_running)
        {
            while (true)
            {
                byte[]? data = null;
                try
                {
                    using var collected = new MemoryStream();
                    while (true)
                    {
                        var n = _broadcast!.Receive(buffer);
                        collected.Write(buffer, 0, n);
                        if (n < RECEIVE_BUFFER_SIZE)
                        {
                            break;
                        }
                    }
                    data = collected.ToArray();
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.TimedOut)
                {
                    data = null;
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    return;
                }
                if (data is { Length: > 0 })
                {
                    HandleData(data);
                }
                else
                {
                    break;
                }
            }
            var now = RealNow();
            BroadcastPing(now);
            TimeoutNodes(now);
            Thread.Sleep(100);
        }
    }

    private void HandleData(byte[] data)
    {
        var message = Message.FromJsonBytes(data);
        if (message is null || !message.PassesReceiveFilter(_nodeId))
        {
            return;
        }
        if (message.Type == "pong")
        {
            lock (_lock)
            {
                _nodes[message.Source] = (message.Data ?? new PyDict(), RealNow());
            }
        }
    }

    private void TimeoutNodes(double now)
    {
        lock (_lock)
        {
            foreach (var key in _nodes.Where(pair => pair.Value.LastPong + NODE_TIMEOUT_SECONDS < now).Select(pair => pair.Key).ToList())
            {
                _nodes.Remove(key);
            }
        }
    }

    private void BroadcastPing(double now)
    {
        if (_lastPing is null || _lastPing.Value + NODE_PING_SECONDS < now)
        {
            _lastPing = now;
            BroadcastMessage(new Message("ping", _nodeId));
        }
    }

    private void BroadcastMessage(Message message)
    {
        _broadcast!.SendTo(message.ToJsonBytes(), _group);
    }

    public void OpenCommandConnection(string remoteNodeId)
    {
        _remoteNodeId = remoteNodeId;
        var listen = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _commandListen = listen;
        listen.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listen.Bind(_commandEndpoint);
        listen.Listen(1);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            BroadcastMessage(new Message("open_connection", _nodeId, remoteNodeId, new PyDict
            {
                ["command_ip"] = _commandEndpoint.Address.ToString(),
                ["command_port"] = (long)_commandEndpoint.Port,
            }));
            if (listen.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead))
            {
                _commandChannel = listen.Accept();
                _commandChannel.Blocking = true;
                return;
            }
        }
        throw new IOException("Remote party failed to attempt the command socket connection!");
    }

    private void CloseCommandConnection()
    {
        if (_remoteNodeId is null)
        {
            return;
        }
        if (_broadcast is not null)
        {
            BroadcastMessage(new Message("close_connection", _nodeId, _remoteNodeId));
        }
        _commandChannel?.Dispose();
        _commandChannel = null;
        _commandListen?.Dispose();
        _commandListen = null;
        _remoteNodeId = null;
    }

    /// <summary>The reply's data, null when the reply carries none (remote_execution.py returns the missing data as None).</summary>
    public PyDict? RunCommand(string command, bool unattended, string execMode)
    {
        var message = new Message("command", _nodeId, _remoteNodeId, new PyDict
        {
            ["command"] = command,
            ["unattended"] = unattended,
            ["exec_mode"] = execMode,
        });
        _commandChannel!.Send(message.ToJsonBytes());
        var buffer = new byte[RECEIVE_BUFFER_SIZE];
        using var collected = new MemoryStream();
        while (true)
        {
            var n = _commandChannel.Receive(buffer);
            collected.Write(buffer, 0, n);
            if (n < RECEIVE_BUFFER_SIZE)
            {
                break;
            }
        }
        var reply = collected.Length > 0 ? Message.FromJsonBytes(collected.ToArray()) : null;
        if (reply is not null && reply.PassesReceiveFilter(_nodeId) && reply.Type == "command_result")
        {
            return reply.Data;
        }
        throw new IOException("Remote party failed to send a valid response!");
    }

    /// <summary>A protocol message: UTF-8 JSON with version, magic, type, source and optional dest and data.</summary>
    public sealed class Message(string type, string source, string? dest = null, PyDict? data = null)
    {
        public string Type { get; } = type;

        public string Source { get; } = source;

        public string? Dest { get; } = dest;

        public PyDict? Data { get; } = data;

        public bool PassesReceiveFilter(string nodeId)
        {
            return Source != nodeId && (string.IsNullOrEmpty(Dest) || Dest == nodeId);
        }

        public byte[] ToJsonBytes()
        {
            var json = new PyDict { ["version"] = (long)PROTOCOL_VERSION, ["magic"] = PROTOCOL_MAGIC, ["type"] = Type, ["source"] = Source };
            if (!string.IsNullOrEmpty(Dest))
            {
                json["dest"] = Dest;
            }
            if (Data is not null && Data.Count > 0)
            {
                json["data"] = Data;
            }
            return Encoding.UTF8.GetBytes(PyJson.Dumps(json, ensureAscii: false));
        }

        public static Message? FromJsonBytes(byte[] bytes)
        {
            try
            {
                var json = PyValue.AsDict(PyJson.Loads(new UTF8Encoding(false, true).GetString(bytes)));
                if (!PyValue.PyEquals(json["version"], (long)PROTOCOL_VERSION) || !PyValue.PyEquals(json["magic"], PROTOCOL_MAGIC))
                {
                    return null;
                }
                return new Message(PyValue.ToStr(json["type"]), PyValue.ToStr(json["source"]), json.Get("dest") as string, json.Get("data") as PyDict);
            }
            catch (Exception exception) when (exception is PyException or KeyNotFoundException or DecoderFallbackException)
            {
                return null;
            }
        }
    }
}
