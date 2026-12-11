using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's PIE-protection scenarios, check for check: no grant beside a PIE, and a grant stops only a PIE it started.</summary>
public sealed class PieOwnershipTests : IDisposable
{
    private const string EDITOR_CMD = "UnrealEditor.exe C:/x/MyGame.uproject";

    private const string STOPPED = "ORCH_STOPPED";

    private const string PIE_UP = "ORCH_PIE=1";

    private const string PIE_DOWN = "ORCH_PIE=0";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private void Editor(int pid = 50)
    {
        h.Env.Proc(pid, 1, "unrealeditor.exe", null, EDITOR_CMD);
    }

    private static string? StoppedPie(string code)
    {
        return code == Orchestrator.PIE_STOP ? STOPPED : PIE_DOWN;
    }

    private void WriteReport(int pid, bool pie, double? at = null, double? since = null, bool byInput = false)
    {
        var path = h.Paths.EditorReportPath(pid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var report = new PyDict { ["pid"] = (long)pid, ["pie"] = pie, ["at"] = at ?? h.Env.Clock };
        if (since is not null)
        {
            report["pieSince"] = since.Value;
            report["pieByInput"] = byInput;
        }
        File.WriteAllText(path, PyJson.Dumps(report));
    }

    private void SetProbe(bool running, int pid = 60)
    {
        using var db = h.Orch.connect();
        db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = running, ["editor_pid"] = (long)pid, ["reachable"] = true })));
    }

    private string QueuedId()
    {
        using var db = h.Orch.connect();
        return PyStr.Head(db.QueryOne("SELECT id FROM grants WHERE state='queued' ORDER BY seq")!.Str("id"), 8);
    }

    private int Stops()
    {
        return h.Env.EditorCalls.Count(c => c == Orchestrator.PIE_STOP);
    }

    private string Journal()
    {
        return File.ReadAllText(h.Paths.EventsPath);
    }

    private PyDict Feed()
    {
        h.Tick();
        return h.StatusFeed();
    }

    [Theory]
    [InlineData("PIE")]
    [InlineData("Editor")]
    [InlineData("Build")]
    [InlineData("Sync")]
    public void AGrantWaitsBehindAPieTheEditorReports(string kind)
    {
        Editor(60);
        WriteReport(60, true, since: h.Env.Clock - 5, byInput: true);
        var (code, text) = h.Cli(100, "acquire", "--kind", kind, "--purpose", "x", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running in editor 60", text);
        WriteReport(60, false);
        (code, text) = h.Cli(100, "acquire", "--wait", "0", "--id", QueuedId());
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", text);
    }

    [Fact]
    public void ALoneCommandIsRefusedBehindItAndASharedTestIsNot()
    {
        Editor(60);
        WriteReport(60, true, since: h.Env.Clock);
        var result = h.Bash(100, OrchHarness.BUILD);
        Assert.True(OrchHarness.Denied(result));
        Assert.Contains("PIE is running", OrchHarness.Reason(result));
        Assert.Equal(0, h.Cli(100, "acquire", "--kind", "Test", "--purpose", "x", "--wait", "0").Code);
    }

    [Fact]
    public void APieInAnyEditorOnTheProjectCounts()
    {
        Editor(60);
        Editor(61);
        WriteReport(61, true, since: h.Env.Clock);
        var (code, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("editor 61", text);
    }

    [Fact]
    public void AFreshNoOutranksAProbeThatSaysOneIsUp()
    {
        Editor(60);
        WriteReport(60, false);
        SetProbe(true);
        Assert.Equal(0, h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0").Code);
    }

    [Fact]
    public void AStaleNoIsNoAnswerAndTheProbeDecides()
    {
        Editor(60);
        WriteReport(60, false, h.Env.Clock - Orchestrator.EDITOR_REPORT_TTL - 1);
        SetProbe(true);
        var (code, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running", text);

        h.Reset();
        Editor(60);
        WriteReport(60, false, h.Env.Clock - Orchestrator.EDITOR_REPORT_TTL - 1);
        SetProbe(false);
        Assert.Equal(0, h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0").Code);
    }

    [Fact]
    public void AStaleUpStillCountsUntilTheEditorWouldBeFrozen()
    {
        Editor(60);
        WriteReport(60, true, h.Env.Clock - Orchestrator.EDITOR_REPORT_TTL - 1, h.Env.Clock - 100, true);
        SetProbe(false);
        var (code, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running", text);
        WriteReport(60, true, h.Env.Clock - Orchestrator.FROZEN_EDITOR_SECONDS - 1, h.Env.Clock - 900, true);
        SetProbe(false);
        Assert.Equal(0, h.Cli(100, "acquire", "--wait", "0", "--id", QueuedId()).Code);
    }

    [Fact]
    public void AReportFromAGoneProcessCountsForNothing()
    {
        Editor(60);
        WriteReport(61, true, since: h.Env.Clock);
        Assert.Equal(0, h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0").Code);
    }

    [Fact]
    public void APieUnderAGrantIsNoOccupantUntilItEnds()
    {
        Editor(60);
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "x", "--wait", "0");
        WriteReport(60, true, since: h.Env.Clock + 1, byInput: true);
        var feed = Feed();
        Assert.Empty((List<object?>)feed["occupants"]!);
        Assert.Equal(true, ((PyDict)((List<object?>)feed["editors"]!)[0]!)["pie"]);
        Assert.False(OrchHarness.Denied(h.Bash(100, OrchHarness.BUILD)));
        h.Post(100);
        h.Advance(2);
        WriteReport(60, true, since: h.Env.Clock - 1, byInput: true);
        h.Cli(100, "finish", "--evidence", "built");
        var (code, text) = h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("PIE is running in editor 60", text);
    }

    [Fact]
    public void TheReportSavesAskingTheEditor()
    {
        h.Env.Editor = StoppedPie;
        Editor();
        WriteReport(50, true, since: h.Env.Clock, byInput: true);
        using var db = h.Orch.connect();
        h.Orch.refresh_pie_probe(db, h.Env.TakeSnapshot(), true);
        var probe = (PyDict)PyJson.Loads(db.MetaGet("pie_probe")!)!;
        Assert.Empty(h.Env.EditorCalls);
        Assert.Equal(true, probe["running"]);
        Assert.Equal(50L, probe["editor_pid"]);
        WriteReport(50, false, h.Env.Clock - Orchestrator.EDITOR_REPORT_TTL - 1);
        h.Orch.refresh_pie_probe(db, h.Env.TakeSnapshot(), true);
        Assert.Equal(new[] { Orchestrator.PIE_PROBE }, h.Env.EditorCalls);
    }

    private (int Code, string Text) FinishWithReport(string kind = "Editor", double sinceOffset = 1, bool byInput = false, bool keep = false, double? startedOffset = null)
    {
        h.Reset();
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", kind, "--purpose", "x", "--wait", "0");
        var granted = h.Active()[0].Real("acquired_at");
        if (startedOffset is not null)
        {
            using var db = h.Orch.connect();
            db.Tx(() => db.Execute("UPDATE grants SET pie_started=1, started_at=?", granted + startedOffset.Value));
        }
        h.Advance(5);
        WriteReport(50, true, since: granted + sinceOffset, byInput: byInput);
        h.Env.EditorCalls.Clear();
        return keep ? h.Cli(100, "finish", "--evidence", "x", "--keep-pie") : h.Cli(100, "finish", "--evidence", "x");
    }

    [Theory]
    [InlineData(-30, true, null, false)]
    [InlineData(-30, false, null, false)]
    [InlineData(1, true, null, false)]
    [InlineData(1, false, null, true)]
    [InlineData(2, true, 1.0, true)]
    [InlineData(1, true, 2.0, false)]
    public void FinishStopsOnlyAPieItsGrantStarted(double sinceOffset, bool byInput, double? startedOffset, bool stops)
    {
        var (code, text) = FinishWithReport(sinceOffset: sinceOffset, byInput: byInput, startedOffset: startedOffset);
        Assert.Equal(0, code);
        Assert.Contains("FINISHED", text);
        Assert.Equal(stops ? 1 : 0, Stops());
        Assert.Contains(stops ? "(stopped its PIE)" : "(left a PIE running: not started by this grant)", text);
        Assert.Equal(!stops, Journal().Contains("pie-left", StringComparison.Ordinal));
    }

    [Fact]
    public void ABuildGrantStillStopsNothing()
    {
        var (_, text) = FinishWithReport(kind: "Build");
        Assert.Equal(0, Stops());
        Assert.DoesNotContain("left", text);
    }

    [Fact]
    public void TheEditorSaysNoPieSoNothingRunsInIt()
    {
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", "Editor", "--purpose", "x", "--wait", "0");
        WriteReport(50, false);
        h.Env.EditorCalls.Clear();
        var (_, text) = h.Cli(100, "finish", "--evidence", "x");
        Assert.Empty(h.Env.EditorCalls);
        Assert.DoesNotContain("PIE", text);
    }

    [Fact]
    public void FinishWithNothingToGoOn()
    {
        var answer = PIE_DOWN;
        h.Env.Editor = _ => answer;
        Editor();
        h.Cli(100, "acquire", "--kind", "Editor", "--purpose", "x", "--wait", "0");
        answer = PIE_UP;
        h.Env.EditorCalls.Clear();
        var (_, text) = h.Cli(100, "finish", "--evidence", "x");
        Assert.DoesNotContain(Orchestrator.PIE_STOP, h.Env.EditorCalls);
        Assert.Contains("left a PIE running", text);

        h.Reset();
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", "Editor", "--purpose", "x", "--wait", "0");
        h.Env.EditorCalls.Clear();
        (_, text) = h.Cli(100, "finish", "--evidence", "x");
        Assert.DoesNotContain(Orchestrator.PIE_STOP, h.Env.EditorCalls);
        Assert.DoesNotContain("PIE", text);

        h.Reset();
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", "Editor", "--purpose", "x", "--wait", "0");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE grants SET pie_started=1, started_at=acquired_at"));
        }
        h.Env.EditorCalls.Clear();
        (_, text) = h.Cli(100, "finish", "--evidence", "x");
        Assert.Equal(1, Stops());
        Assert.Contains("stopped its PIE", text);

        using (var db = h.Orch.connect())
        {
            var row = db.QueryOne("SELECT 0 AS pie_started, 0 AS started_at, 5 AS acquired_at, '{}' AS evidence")!;
            Assert.Equal("unknown", Orchestrator.pie_verdict(row, new PyDict { ["pie"] = true, ["at"] = 1L }));
            Assert.Equal("none", Orchestrator.pie_verdict(row, new PyDict { ["pie"] = false, ["at"] = 1L }));
        }
    }

    [Fact]
    public void ReleasePieOverridesAndTheirLimits()
    {
        h.Env.Editor = _ => STOPPED;
        Editor();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        var itsPieCameUp = h.Env.Clock + 1;
        h.Advance(2);
        h.Cli(100, "finish", "--evidence", "its chain left a PIE up");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        h.Cli(200, "finish", "--keep-pie", "--evidence", "found it there");
        WriteReport(50, true, since: itsPieCameUp);
        Assert.Equal(2, h.Cli(300, "release-pie").Code);
        Assert.Equal(2, h.Cli(300, "release-pie", "--master").Code);
        var (code, text) = h.Cli(100, "release-pie");
        Assert.Equal(0, code);
        Assert.Contains("stopped the PIE", text);
        (code, text) = h.Cli(300, "release-pie", "--master", "--reason", "idle, blocks the queue");
        Assert.Equal(0, code);
        Assert.Contains("stopped the PIE", text);

        WriteReport(50, false);
        (code, text) = h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "D", "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", text);
        (code, text) = h.Cli(300, "release-pie", "--master", "--reason", "looks stuck");
        Assert.Equal(2, code);
        Assert.DoesNotContain("stopped the PIE", text);
        (code, text) = h.Cli(300, "release-pie", "--master", "--past-holder", "--reason", "its PIE is not running anything");
        Assert.Equal(0, code);
        Assert.Contains("stopped the PIE", text);

        h.Cli(200, "finish", "--evidence", "done");
        h.Cli(null, "hold", "on");
        Assert.DoesNotContain("stopped the PIE", h.Cli(300, "release-pie", "--master", "--reason", "x").Out);
        h.Cli(null, "hold", "off");
    }

    private string HoldWithOneWaiting(Func<string, string?> answer)
    {
        h.Reset();
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        h.Env.Editor = answer;
        return h.Active("Build")[0].Str("id");
    }

    private string GrantState(string id)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT state FROM grants WHERE id=?", id)!.Str("state");
    }

    [Theory]
    [InlineData(-30, true, false)]
    [InlineData(5, true, false)]
    [InlineData(5, false, true)]
    public void AReclaimStopsOnlyAPieItsGrantStarted(double sinceOffset, bool byInput, bool stops)
    {
        var id = HoldWithOneWaiting(StoppedPie);
        var granted = h.Active("Build")[0].Real("acquired_at");
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 30);
        WriteReport(50, true, since: granted + sinceOffset, byInput: byInput);
        h.Env.EditorCalls.Clear();
        h.Tick();
        Assert.Equal(stops ? 1 : 0, Stops());
        Assert.Equal("done", GrantState(id));
        Assert.Contains((stops ? "stopped PIE: reclaimed grant " : "left a PIE running after reclaiming grant ") + PyStr.Head(id, 8), Journal());
    }

    [Fact]
    public void AReclaimWithNothingToGoOnAsksAndLeavesIt()
    {
        var id = HoldWithOneWaiting(_ => PIE_UP);
        h.Env.EditorCalls.Clear();
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 30);
        h.Tick();
        Assert.Equal(0, Stops());
        Assert.Contains(Orchestrator.PIE_PROBE, h.Env.EditorCalls);
        Assert.Equal("done", GrantState(id));
        Assert.Contains("release-pie", OrchHarness.Dump(h.Post(100)));
    }

    [Fact]
    public void AReclaimWithNoAnswerWaitsAndThenStopsNothing()
    {
        var id = HoldWithOneWaiting(_ => null);
        h.Env.EditorCalls.Clear();
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 30);
        h.Tick();
        Assert.Equal("releasing", GrantState(id));
        h.Advance(Orchestrator.RECLAIM_PIE_WAIT);
        h.Tick();
        Assert.Equal("done", GrantState(id));
        Assert.Equal(0, Stops());
    }

    private (int Code, string Text) ReleasedBy(double sinceOffset, bool byInput = false)
    {
        h.Reset();
        h.Env.Editor = code => code == Orchestrator.PIE_STOP ? STOPPED : PIE_DOWN;
        Editor();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "x", "--wait", "0");
        var granted = h.Active()[0].Real("acquired_at");
        h.Advance(10);
        h.Cli(100, "finish", "--evidence", "x");
        h.Advance(1);
        WriteReport(50, true, since: granted + sinceOffset, byInput: byInput);
        h.Env.EditorCalls.Clear();
        return h.Cli(100, "release-pie");
    }

    [Fact]
    public void ReleasePieGetsTheSameCare()
    {
        var (code, text) = ReleasedBy(5);
        Assert.Equal(0, code);
        Assert.Contains("stopped the PIE", text);
        Assert.Equal(1, Stops());
        foreach (var (offset, byInput) in new[] { (5.0, true), (-30.0, false), (10.5, false) })
        {
            (code, text) = ReleasedBy(offset, byInput);
            Assert.Equal(2, code);
            Assert.Contains("not yours", text);
            Assert.Equal(0, Stops());
        }
    }

    [Fact]
    public void ReleasePieWithNothingToGoOn()
    {
        var answer = PIE_DOWN;
        h.Env.Editor = code => code == Orchestrator.PIE_PROBE ? answer : STOPPED;
        Editor();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "x", "--wait", "0");
        h.Cli(100, "finish", "--evidence", "x");
        answer = PIE_UP;
        var (code, text) = h.Cli(100, "release-pie");
        Assert.Equal(2, code);
        Assert.Contains("--master", text);
        Assert.DoesNotContain("stopped", text);
        (code, text) = h.Cli(300, "release-pie", "--master", "--reason", "checked: idle, not the user's");
        Assert.Equal(0, code);
        Assert.Contains("stopped the PIE", text);
        answer = PIE_DOWN;
        (code, text) = h.Cli(100, "release-pie");
        Assert.Equal(0, code);
        Assert.Contains("no PIE was running", text);
    }

    private PyDict? Prompt()
    {
        return h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "looks good", ["session_id"] = "s" });
    }

    [Fact]
    public void KeepPieKeepsOnlyItsOwn()
    {
        var (_, text) = FinishWithReport(sinceOffset: -30, byInput: true, keep: true);
        Assert.Contains("left a PIE running", text);
        Assert.DoesNotContain("kept", text);
        using (var db = h.Orch.connect())
        {
            Assert.Null(db.MetaGet("pie_handoff"));
        }
        h.Env.EditorCalls.Clear();
        Prompt();
        Assert.Equal(0, Stops());

        (_, text) = FinishWithReport(keep: true);
        Assert.Contains("kept for the user", text);
        Assert.Equal(0, Stops());
        h.Env.EditorCalls.Clear();
        var result = Prompt();
        Assert.Equal(1, Stops());
        Assert.Contains("Stopped the PIE you left running", OrchHarness.Dump(result));

        FinishWithReport(keep: true);
        h.Advance(3);
        WriteReport(50, true, since: h.Env.Clock, byInput: true);
        h.Env.EditorCalls.Clear();
        Prompt();
        Assert.Equal(0, Stops());
        Assert.Contains("left a PIE running: it came up after", Journal());

        FinishWithReport(keep: true);
        WriteReport(50, true);
        h.Env.EditorCalls.Clear();
        Prompt();
        Assert.Equal(0, Stops());
        Assert.Contains("nothing says it is the one handed over", Journal());

        FinishWithReport(keep: true);
        WriteReport(50, false);
        h.Env.EditorCalls.Clear();
        Prompt();
        Assert.Empty(h.Env.EditorCalls);
    }

    [Fact]
    public void ATransferBringsThePieWithIt()
    {
        h.Env.Editor = StoppedPie;
        Editor();
        h.RunHook(200, "UserPromptSubmit", new PyDict { ["prompt"] = "x", ["session_id"] = "s200" });
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        var cameUp = h.Env.Clock + 1;
        h.Advance(5);
        Assert.Equal(0, h.Cli(100, "transfer", "--id", PyStr.Head(h.Active()[0].Str("id"), 8), "--to", OrchHarness.Owner(200)).Code);
        h.Advance(5);
        WriteReport(50, true, since: cameUp);
        h.Env.EditorCalls.Clear();
        var (_, text) = h.Cli(200, "finish", "--evidence", "x");
        Assert.Equal(1, Stops());
        Assert.Contains("stopped its PIE", text);
    }

    [Theory]
    [InlineData("Build", true, 0)]
    [InlineData("PIE", false, 1)]
    public void HoldStopPieStopsOnlyTheHolders(string kind, bool byInput, int stops)
    {
        h.Env.Editor = StoppedPie;
        Editor();
        h.Cli(100, "acquire", "--kind", kind, "--purpose", "x", "--wait", "0");
        var granted = h.Active()[0].Real("acquired_at");
        h.Advance(5);
        WriteReport(50, true, since: granted + 1, byInput: byInput);
        h.Env.EditorCalls.Clear();
        h.Cli(null, "hold", "on", "--stop-pie", "--source", "cli");
        Assert.Equal(stops, Stops());
        h.Cli(null, "hold", "off");
    }

    [Fact]
    public void TheFeedSaysWhetherTheHolderOwnsThePie()
    {
        Editor(60);
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        var granted = h.Active()[0].Real("acquired_at");
        Assert.Equal(false, ((PyDict)Feed()["lane"]!)["ownsPie"]);
        h.Advance(5);
        WriteReport(60, true, since: granted + 1, byInput: true);
        Assert.Equal(false, ((PyDict)Feed()["lane"]!)["ownsPie"]);
        WriteReport(60, true, since: granted + 1);
        Assert.Equal(true, ((PyDict)Feed()["lane"]!)["ownsPie"]);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal(false, ((PyDict)((List<object?>)Feed()["queue"]!)[0]!)["ownsPie"]);
    }
}
