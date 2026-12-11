using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's restart and bare-name scenarios: a resumed session keeps its channels and mail, and a bare name reaches its agent.</summary>
public sealed class SessionMailTests : IDisposable
{
    private const string MEMBERS = "channel_members:";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private static string Owner(int pid)
    {
        return OrchHarness.Owner(pid);
    }

    private (int Code, string Out) Astra(params string[] argv)
    {
        return h.Cli(200, ["--as", "astra-build-fix", .. argv]);
    }

    private List<string> MembersOf(string work)
    {
        using var db = h.Orch.connect();
        var raw = db.MetaGet(MEMBERS + work, "[]")!;
        return ((List<object?>)PyJson.Loads(raw)!).Select(PyValue.ToStr).ToList();
    }

    private bool HasChannel(string work)
    {
        using var db = h.Orch.connect();
        return db.MetaGet(MEMBERS + work) is not null;
    }

    private static string ContextOf(PyDict? result)
    {
        return result?.Get("hookSpecificOutput") is PyDict output && output.Get("additionalContext") is string text ? text : "";
    }

    private PyDict? Started(int pid, string session)
    {
        return h.RunHook(pid, "SessionStart", new PyDict { ["session_id"] = session });
    }

    private PyDict? Tool(int pid, string @event, string session)
    {
        return h.RunHook(pid, @event, new PyDict { ["tool_name"] = "Read", ["tool_input"] = new PyDict(), ["session_id"] = session });
    }

    private string Journal()
    {
        return File.ReadAllText(h.Paths.EventsPath);
    }

    private void Registered(int pid, string body)
    {
        Directory.CreateDirectory(h.Paths.ClaudeSessionsDir);
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, pid + ".json"), body);
    }

    [Fact]
    public void ARestartKeepsChannelsAndMail()
    {
        Started(100, "sess-A");
        h.Cli(100, "inbox", "build-fix");
        Astra("inbox", "build-fix");
        h.Cli(300, "inbox", "build-fix");
        Astra("msg", "--to", Owner(100), "direct before the restart");
        h.Env.Kill(100);
        h.Tick();
        Assert.Contains(Owner(100), Astra("msg", "--to", "build-fix", "sent while it was down").Out);

        h.Env.Proc(400, 1, "claude.exe");
        var text = ContextOf(Started(400, "sess-A"));
        Assert.Contains("direct before the restart", text);
        Assert.Contains("sent while it was down", text);
        Assert.Equal([Owner(400), "agent:astra-build-fix", Owner(300)], MembersOf("build-fix"));
        Assert.Contains("took over 2 message(s) and 1 channel(s) from " + Owner(100), Journal());

        var sent = Astra("msg", "--to", "build-fix", "after the restart").Out;
        Assert.Contains(Owner(400), sent);
        Assert.DoesNotContain(Owner(100), sent);
        Assert.Contains("after the restart", ContextOf(Tool(400, "PostToolUse", "sess-A")));
        Assert.Equal("", ContextOf(Tool(400, "PostToolUse", "sess-A")));

        Astra("msg", "--to", Owner(100), "a reply to the old address");
        Tool(400, "PreToolUse", "sess-A");
        Assert.Contains("a reply to the old address", ContextOf(Tool(400, "PostToolUse", "sess-A")));
    }

    [Fact]
    public void ASessionAlreadyBackOnTheChannelIsNotOnItTwice()
    {
        Started(100, "sess-A");
        h.Cli(100, "inbox", "build-fix");
        Astra("inbox", "build-fix");
        h.Env.Kill(100);
        h.Tick();
        h.Env.Proc(400, 1, "claude.exe");
        h.Cli(400, "inbox", "build-fix");
        Started(400, "sess-A");
        Assert.Equal([Owner(400), "agent:astra-build-fix"], MembersOf("build-fix"));
    }

    [Fact]
    public void ALiveOwnerKeepsItsMail()
    {
        Started(100, "sess-A");
        h.Cli(100, "inbox", "build-fix");
        h.Cli(200, "msg", "--to", Owner(100), "still yours");
        h.Env.Proc(400, 1, "claude.exe");
        Started(400, "sess-A");
        Assert.Contains(Owner(100), MembersOf("build-fix"));
        Assert.DoesNotContain(Owner(400), MembersOf("build-fix"));
        Assert.Contains("still yours", h.Cli(100, "inbox").Out);
    }

    [Fact]
    public void AnOwnerWithNoSessionIdMovesNothing()
    {
        h.Cli(100, "inbox", "build-fix");
        h.Cli(200, "msg", "--to", Owner(100), "for the first");
        h.Env.Kill(100);
        h.Tick();
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "PreToolUse", new PyDict { ["tool_name"] = "Read", ["tool_input"] = new PyDict() });
        Assert.Contains(Owner(100), MembersOf("build-fix"));
        Assert.DoesNotContain(Owner(400), MembersOf("build-fix"));
        using var db = h.Orch.connect();
        Assert.Equal(1, db.QueryOne("SELECT COUNT(*) c FROM inbox WHERE owner=? AND delivered=0", Owner(100))!.Int("c"));
    }

    [Fact]
    public void ARestartOfASessionWithNoHooks()
    {
        Registered(100, "{\"pid\": 100, \"sessionId\": \"sess-H\"}");
        h.Cli(100, "inbox", "build-fix");
        using (var db = h.Orch.connect())
        {
            var row = Orchestrator.get_owner(db, Owner(100))!;
            Assert.Equal("sess-H", row.Str("session_id"));
            Assert.False(row.Truthy("hooked"));
        }
        h.Cli(100, "task", "start", "Long job");
        using (var db = h.Orch.connect())
        {
            Assert.Equal("", db.QueryOne("SELECT session_id FROM tasks")!.Str("session_id"));
        }
        Astra("inbox", "build-fix");
        h.Env.Kill(100);
        h.Tick();
        Astra("msg", "--to", "build-fix", "sent while it was down");
        h.Env.Proc(400, 1, "claude.exe");
        Registered(400, "{\"pid\": 400, \"sessionId\": \"sess-H\"}");
        Assert.Contains("sent while it was down", h.Cli(400, "inbox").Out);
        Assert.Equal([Owner(400), "agent:astra-build-fix"], MembersOf("build-fix"));
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("\"text\"")]
    [InlineData("7")]
    [InlineData("null")]
    [InlineData("{\"pid\": 100, \"sessionId\": 5}")]
    [InlineData("{\"pid\": 9, \"sessionId\": \"other\"}")]
    [InlineData("{not json")]
    public void ARegistryFileThatSaysNothingGivesNoSessionIdAndNoError(string body)
    {
        Registered(100, body);
        Assert.Equal(0, h.Cli(100, "heartbeat").Code);
        using var db = h.Orch.connect();
        Assert.Equal("", Orchestrator.get_owner(db, Owner(100))!.Str("session_id"));
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("\"text\"")]
    [InlineData("7")]
    [InlineData("null")]
    public void ARegistryFileThatIsNotAnObjectRefusesNobody(string body)
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        Registered(100, body);
        var refused = h.Bash(200, OrchHarness.BUILD);
        Assert.True(OrchHarness.Denied(refused));
        Assert.DoesNotContain("internal error", OrchHarness.Reason(refused));
        using var db = h.Orch.connect();
        Assert.Equal("working", h.Orch.owner_state(Orchestrator.get_owner(db, Owner(100)), h.Env.TakeSnapshot()));
        Assert.Equal(0, h.Orch.registry_idle_since(100));
        Assert.Empty(h.Orch.running_sessions(h.Env.TakeSnapshot()));
    }

    [Fact]
    public void ABareNameThatIsAnAgentReachesThatAgent()
    {
        Astra("heartbeat");
        var (code, output) = h.Cli(100, "msg", "--to", "astra-build-fix", "hello");
        Assert.Equal(0, code);
        Assert.Contains("SENT to agent:astra-build-fix", output);
        Assert.False(HasChannel("astra-build-fix"));
        Assert.Contains("hello", Astra("inbox").Out);
        Assert.Contains("SENT to agent:astra-build-fix", h.Cli(100, "msg", "--to", " Astra-Build-Fix ", "again").Out);
    }

    [Fact]
    public void AChannelMadeByThatMistakeDoesNotKeepCatchingTheName()
    {
        h.Cli(200, "--as", "astra-y", "heartbeat");
        using (var db = h.Orch.connect())
        {
            db.MetaSet(MEMBERS + "astra-y", "[\"" + Owner(100) + "\"]");
        }
        Assert.Contains("SENT to agent:astra-y", h.Cli(100, "msg", "--to", "astra-y", "past the mistake").Out);
    }

    [Fact]
    public void AnAgentIdNobodyHasIsRefusedNotAChannel()
    {
        var (code, output) = h.Cli(100, "msg", "--to", "agent:nobody", "x");
        Assert.Equal(2, code);
        Assert.Contains("no agent", output);
        Assert.False(HasChannel("agent:nobody"));
    }

    [Fact]
    public void ChannelsStillWorkBesideAgentNames()
    {
        var output = h.Cli(100, "msg", "--to", "build-fix", "the brief").Out;
        Assert.Contains("SENT to the build-fix backlog", output);
        Assert.Contains("new channel", output);
        output = h.Cli(100, "msg", "--to", "build-fix", "more").Out;
        Assert.Contains("SENT to the build-fix backlog", output);
        Assert.DoesNotContain("new channel", output);
        output = Astra("inbox", "build-fix").Out;
        Assert.Contains("the brief", output);
        Assert.Contains("more", output);

        h.Cli(200, "--as", "menu", "inbox", "menu");
        h.Cli(300, "inbox", "menu");
        output = h.Cli(100, "msg", "--to", "menu", "to everyone").Out;
        Assert.Contains("agent:menu", output);
        Assert.Contains(Owner(300), output);
        output = h.Cli(200, "--as", "menu", "msg", "--to", "menu", "from the namesake").Out;
        Assert.Contains(Owner(300), output);
        Assert.DoesNotContain("agent:menu", output);
        Assert.Contains("SENT to the solo backlog", h.Cli(200, "--as", "solo", "msg", "--to", "solo", "not to myself").Out);
    }
}
