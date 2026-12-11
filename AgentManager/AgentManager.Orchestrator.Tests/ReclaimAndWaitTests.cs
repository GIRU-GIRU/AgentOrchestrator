using System.Text.Json;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's checks for the reclaim's PIE stop, a waiter woken by a message, the busy-editor probe and guard's owner.</summary>
public sealed class ReclaimAndWaitTests : IDisposable
{
    private const string STOPPED = "ORCH_STOPPED";

    private const string EDITOR_CALL = "python Tools/Orchestrator/tools/ue_python.py probe.py";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private void StartEditor(Func<string, string?> answer)
    {
        h.Env.Editor = answer;
        h.Env.Proc(700, 1, "UnrealEditor.exe", cmd: "\"C:\\UE\\UnrealEditor.exe\" \"C:\\x\\MyGame.uproject\"");
    }

    private static string? StoppedPie(string code)
    {
        return code == Orchestrator.PIE_STOP ? STOPPED : "ORCH_PIE=0";
    }

    private void RemotePythonRunning()
    {
        h.Env.Proc(60, 1, "python.exe", cmd: "python Tools/Orchestrator/tools/ue_python.py step.py");
    }

    /// <summary>A reclaim stops only a PIE its grant started, and these tests are about how that stop is timed, so the holder started one.</summary>
    private string HoldLaneWithOneWaiting()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE grants SET pie_started=1, started_at=acquired_at WHERE kind='Build'"));
        return PyStr.Head(h.Active("Build")[0].Str("id"), 8);
    }

    private string QueuedHead()
    {
        using var db = h.Orch.connect();
        return PyStr.Head(db.QueryOne("SELECT id FROM grants WHERE state='queued' ORDER BY seq")!.Str("id"), 8);
    }

    private string State(string id8)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT state FROM grants WHERE id LIKE ?", id8 + "%")!.Str("state");
    }

    private void TurnOver()
    {
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 30);
        h.Tick();
    }

    private string Journal()
    {
        return File.ReadAllText(h.Paths.EventsPath);
    }

    private int Stops()
    {
        return h.Env.EditorCalls.Count(c => c == Orchestrator.PIE_STOP);
    }

    [Fact]
    public void ATurnEndedReclaimStopsThePieBeforeTheNextGrant()
    {
        var id8 = HoldLaneWithOneWaiting();
        var head = QueuedHead();
        string? holderAtStop = null;
        string? headAtStop = null;
        StartEditor(code =>
        {
            if (code == Orchestrator.PIE_STOP)
            {
                holderAtStop = State(id8);
                headAtStop = State(head);
            }
            return StoppedPie(code);
        });

        TurnOver();

        Assert.Equal(1, Stops());
        Assert.Equal("releasing", holderAtStop);
        Assert.Equal("queued", headAtStop);
        Assert.Contains("stopped PIE: reclaimed grant " + id8, Journal());
        Assert.Equal("done", State(id8));
        var (code, text) = h.Cli(200, "acquire", "--id", head, "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", text);
        Assert.Equal(1, Stops());
    }

    [Fact]
    public void AReclaimWaitsOutARunningRemotePython()
    {
        var id8 = HoldLaneWithOneWaiting();
        var head = QueuedHead();
        StartEditor(StoppedPie);
        RemotePythonRunning();

        TurnOver();

        Assert.Equal(0, Stops());
        Assert.Equal("releasing", State(id8));
        Assert.Equal(3, h.Cli(200, "acquire", "--id", head, "--wait", "0").Code);

        h.Env.Kill(60);
        h.Tick();

        Assert.Equal(1, Stops());
        Assert.Equal("done", State(id8));
        Assert.Equal(0, h.Cli(200, "acquire", "--id", head, "--wait", "0").Code);
    }

    [Fact]
    public void AReclaimStopsThePiePastTheWaitWhateverRuns()
    {
        var id8 = HoldLaneWithOneWaiting();
        StartEditor(StoppedPie);
        RemotePythonRunning();
        TurnOver();
        h.Advance(Orchestrator.RECLAIM_PIE_WAIT);
        h.Tick();
        Assert.Equal(1, Stops());
        Assert.Equal("done", State(id8));
    }

    [Fact]
    public void AReclaimRetriesAnEditorThatDoesNotAnswer()
    {
        var id8 = HoldLaneWithOneWaiting();
        const string PROBE = "{\"at\": 7, \"running\": true, \"editor_pid\": 700}";
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.MetaSet("pie_probe", PROBE));
        }
        StartEditor(_ => null);

        TurnOver();
        Assert.Equal("releasing", State(id8));
        Assert.Equal(1, Stops());
        h.Tick();
        Assert.Equal(2, Stops());

        h.Advance(Orchestrator.RECLAIM_PIE_WAIT);
        h.Tick();
        Assert.Equal("done", State(id8));
        Assert.Contains("could not stop PIE", Journal());
        using (var db = h.Orch.connect())
        {
            Assert.Equal(PROBE, db.MetaGet("pie_probe"));
        }
        var told = PyJson.Dumps(h.Post(100));
        Assert.Contains("did not answer", told);
        Assert.Contains("release-pie", told);
    }

    [Fact]
    public void TheShadowDoesNotHoldTheLaneForAnEditorItCannotReach()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Env.Vars["ORCH_SHADOW"] = "1";
        StartEditor(_ => null);
        TurnOver();
        Assert.Equal("done", State(id8));
    }

    [Fact]
    public void AReclaimLeavesTheEditorAloneDuringTheHold()
    {
        StartEditor(StoppedPie);
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Env.EditorCalls.Clear();
        h.Cli(null, "hold", "on");
        h.RunHook(100, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Advance(Orchestrator.STOP_GRACE + 5);
        h.Tick();
        Assert.Empty(h.Active());
        Assert.Empty(h.Env.EditorCalls);
    }

    [Fact]
    public void APlainFinishOfABuildLeavesThePieAlone()
    {
        StartEditor(StoppedPie);
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(100, "finish", "--evidence", "built");
        Assert.Equal(0, Stops());
    }

    private void Notify(int pid, string text)
    {
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("INSERT INTO inbox(owner, created, text) VALUES(?, ?, ?)", OrchHarness.Owner(pid), h.Env.Clock, text));
    }

    private void MessageAfter(double seconds, string text, Action<double>? then = null)
    {
        var sent = false;
        h.Env.ResetSleep();
        h.Env.DuringSleep = slept =>
        {
            if (slept >= seconds && !sent)
            {
                sent = true;
                Notify(200, text);
            }
            then?.Invoke(slept);
        };
    }

    private string QueueBuildBehindAPie()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Env.Proc(201, 200, "bash.exe");
        var (_, queued) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        return queued.Split("id=")[1][..8];
    }

    [Fact]
    public void AMessageEndsAForegroundWaitEarly()
    {
        var id8 = QueueBuildBehindAPie();
        var arrow = char.ConvertFromUtf32(0x2192);
        MessageAfter(30, "Message from #6: that PIE is yours " + arrow);
        var started = h.Env.Clock;

        var (code, text) = h.Cli(200, "acquire", "--id", id8, "--wait", "540");
        h.Env.DuringSleep = null;

        Assert.True(h.Env.Clock - started < 60);
        Assert.Equal(3, code);
        Assert.True(text.All(char.IsAscii), "a piped stdout must not crash the waiter");
        Assert.Contains("Message from #6: that PIE is yours ?", text);
        Assert.Contains("WAITING #1", text);
        Assert.EndsWith("2 dropped.\n", text);

        started = h.Env.Clock;
        (code, text) = h.Cli(200, "acquire", "--id", id8, "--wait", "30");
        Assert.Equal(3, code);
        Assert.Contains("WAITING #1", text);
        Assert.True(h.Env.Clock - started >= 30);
        Assert.DoesNotContain("that PIE is yours", text);

        var context = (string)((PyDict)h.Post(200, "Read")!["hookSpecificOutput"]!)["additionalContext"]!;
        Assert.Contains(arrow, context);
        Assert.Null(h.Post(200, "Read"));

        h.Cli(100, "msg", "--to", OrchHarness.Owner(200), "second");
        (code, text) = h.Cli(200, "acquire", "--id", id8, "--wait", "30");
        Assert.Equal(3, code);
        Assert.Contains("second", text);
        Assert.Contains("second", h.Cli(200, "inbox").Out);
        Assert.Contains("inbox empty", h.Cli(200, "inbox").Out);
    }

    [Fact]
    public void AFirstAcquireWakesForAMessageToo()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Env.Proc(201, 200, "bash.exe");
        h.Cli(200, "heartbeat");
        MessageAfter(30, "Message from #6: hello");
        var started = h.Env.Clock;
        var (code, text) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "540");
        h.Env.DuringSleep = null;
        Assert.Equal(3, code);
        Assert.Contains("hello", text);
        Assert.True(h.Env.Clock - started < 60);
    }

    [Fact]
    public void UntilGrantedDoesNotWakeForAMessage()
    {
        var id8 = QueueBuildBehindAPie();
        MessageAfter(30, "Message from #6: hello", slept =>
        {
            if (slept > 600)
            {
                h.Env.Kill(100);
            }
        });
        var started = h.Env.Clock;
        var (code, text) = h.Cli(200, "acquire", "--id", id8, "--until-granted");
        h.Env.DuringSleep = null;
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", text);
        Assert.True(h.Env.Clock - started > 600);
        Assert.DoesNotContain("hello", text);
        Assert.Contains("hello", PyJson.Dumps(h.Post(200, "Read")));
    }

    [Fact]
    public void ABusyEditorIsNotNoPie()
    {
        var answer = "ORCH_PIE=1";
        StartEditor(_ => answer);
        var (code, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running", text);
        var id8 = text.Split("id=")[1][..8];
        var asked = h.Env.EditorCalls.Count;
        string? before;
        using (var db = h.Orch.connect())
        {
            before = db.MetaGet("pie_probe");
        }

        RemotePythonRunning();
        h.Advance(Orchestrator.PIE_PROBE_TTL + 1);
        (code, text) = h.Cli(100, "acquire", "--id", id8, "--wait", "0");
        Assert.Equal(asked, h.Env.EditorCalls.Count);
        Assert.Equal(3, code);
        Assert.Contains("PIE is running", text);
        using (var db = h.Orch.connect())
        {
            Assert.Equal(before, db.MetaGet("pie_probe"));
        }

        h.Env.Kill(60);
        answer = "ORCH_PIE=0";
        (code, _) = h.Cli(100, "acquire", "--id", id8, "--wait", "0");
        Assert.Equal(0, code);
        Assert.Equal(asked + 1, h.Env.EditorCalls.Count);
    }

    [Fact]
    public void AStaleProbeNeverShutsTheLaneForGood()
    {
        StartEditor(_ => "ORCH_PIE=1");
        var (_, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        var id8 = text.Split("id=")[1][..8];
        RemotePythonRunning();
        h.Advance(Orchestrator.PIE_PROBE_TTL * 3 - 1);
        var (code, inside) = h.Cli(100, "acquire", "--id", id8, "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running", inside);
        h.Advance(2);
        (code, inside) = h.Cli(100, "acquire", "--id", id8, "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", inside);
    }

    [Fact]
    public void GuardFollowsTheGrant()
    {
        var (code, text) = h.Cli(100, "guard", "--operation", "Work");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED", text);

        Assert.False(OrchHarness.Denied(h.Bash(100, EDITOR_CALL)));
        (code, text) = h.Cli(100, "guard", "--operation", "Work");
        Assert.Equal(0, code);
        Assert.StartsWith("ALLOWED", text);
        h.Post(100);
        (code, text) = h.Cli(100, "guard", "--operation", "Work");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED", text);

        h.Bash(100, EDITOR_CALL, new PyDict { ["run_in_background"] = true });
        h.Post(100);
        Assert.Equal(0, h.Cli(100, "guard", "--operation", "Work").Code);
        h.Advance(25);
        (code, text) = h.Cli(100, "guard", "--operation", "Work");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED", text);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        Assert.Equal(0, h.Cli(100, "guard", "--operation", "Work").Code);
        var (other, otherText) = h.Cli(200, "guard", "--operation", "Work");
        Assert.Equal(2, other);
        Assert.Contains("held by", otherText);
        h.Cli(100, "finish", "--evidence", "done");
        (code, text) = h.Cli(100, "guard", "--operation", "Work");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED", text);
    }

    [Fact]
    public void AWaiterThatEndedItsTurnKeepsItsGrant()
    {
        var id8 = QueueBuildBehindAPie();
        h.RunHook(200, "Stop", new PyDict());
        h.RunHook(200, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Advance(Orchestrator.STOP_GRACE + 30);
        h.Cli(200, "heartbeat");
        h.Cli(100, "finish", "--evidence", "done");
        var (code, text) = h.Cli(200, "acquire", "--id", id8, "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", text);

        h.Env.Kill(201);
        h.Advance(6);
        h.Tick();
        Assert.Equal("active", State(id8));
        h.Advance(Orchestrator.STOP_GRACE + 1);
        h.Tick();
        Assert.NotEqual("active", State(id8));
    }

    [Fact]
    public void GuardFindsAChainCutOffFromItsAgent()
    {
        var (code, text) = h.Cli(null, "guard", "--operation", "Work");
        Assert.Equal(1, code);
        Assert.Contains("cannot tell", text);

        h.Cli(100, "heartbeat");
        h.Env.Vars["CLAUDE_PID"] = "100";
        (code, text) = h.Cli(null, "guard", "--operation", "Work");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED", text);
        Assert.Contains("cannot tell", h.Cli(null, "heartbeat").Out);

        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        (code, text) = h.Cli(null, "guard", "--operation", "Work");
        Assert.Equal(0, code);
        Assert.StartsWith("ALLOWED", text);

        double before;
        using (var db = h.Orch.connect())
        {
            before = db.QueryOne("SELECT last_active FROM owners WHERE owner=?", OrchHarness.Owner(100))!.Real("last_active");
        }
        h.Advance(50);
        h.Cli(null, "guard", "--operation", "Work");
        using (var db = h.Orch.connect())
        {
            Assert.Equal(before, db.QueryOne("SELECT last_active FROM owners WHERE owner=?", OrchHarness.Owner(100))!.Real("last_active"));
        }

        h.Env.Vars["CLAUDE_PID"] = "999";
        Assert.Contains("cannot tell", h.Cli(null, "guard", "--operation", "Work").Out);
        h.Env.Proc(998, 1, "notepad.exe");
        h.Env.Vars["CLAUDE_PID"] = "998";
        Assert.Contains("cannot tell", h.Cli(null, "guard", "--operation", "Work").Out);
        h.Env.Vars["CLAUDE_PID"] = "not a number";
        Assert.Contains("cannot tell", h.Cli(null, "guard", "--operation", "Work").Out);
    }
}
