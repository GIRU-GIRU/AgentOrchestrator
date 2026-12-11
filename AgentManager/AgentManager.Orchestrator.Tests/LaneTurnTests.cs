using System.Text.Json;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's lane-turn and hookless-owner scenarios, check for check.</summary>
public sealed class LaneTurnTests : IDisposable
{
    private const string BUILD = OrchHarness.BUILD;

    private const string EDITOR_CALL = "python Tools/Orchestrator/tools/ue_python.py probe.py";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private string HoldLaneWithOneWaiting()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        return PyStr.Head(h.Active("Build")[0].Str("id"), 8);
    }

    private string LaneState(string id8)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT state FROM grants WHERE id LIKE ?", id8 + "%")!.Str("state");
    }

    [Fact]
    public void WithNobodyWaitingAHoldHasNoLimit()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        var held = h.Active("Build")[0].Str("id");
        for (var i = 0; i < 3; i++)
        {
            h.Advance(Orchestrator.LANE_TURN);
            h.Bash(100, "echo hi");
            h.Post(100);
        }

        Assert.False(OrchHarness.Denied(h.Bash(100, BUILD)));
        Assert.Equal(held, h.Active("Build")[0].Str("id"));
    }

    [Fact]
    public void PastItsTurnTheNextLaneCommandIsRefusedAndItCanStillFinish()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Advance(Orchestrator.LANE_TURN - 60);
        Assert.False(OrchHarness.Denied(h.Bash(100, BUILD)));
        h.Post(100);
        h.Advance(120);

        var refused = h.Bash(100, BUILD);
        Assert.True(OrchHarness.Denied(refused));
        Assert.Contains("finish --id " + id8, OrchHarness.Reason(refused));
        Assert.Contains("acquire --kind Build", OrchHarness.Reason(refused));
        Assert.False(OrchHarness.Denied(h.Bash(100, "ls Saved")));
        h.Post(100);

        Assert.Equal(0, h.Cli(100, "finish", "--id", id8, "--evidence", "done").Code);
        Assert.Equal(0, h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0").Code);
        Assert.Single(h.Active("PIE"));
    }

    [Fact]
    public void ALongHoldGetsNoticeWhenTheFirstAgentQueues()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Advance(Orchestrator.LANE_TURN + 300);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        h.Advance(Orchestrator.LANE_TURN_NOTICE - 30);
        Assert.False(OrchHarness.Denied(h.Bash(100, EDITOR_CALL)));
        h.Post(100);
        h.Advance(60);
        Assert.True(OrchHarness.Denied(h.Bash(100, EDITOR_CALL)));
    }

    [Fact]
    public void TheTurnNoteShowsTheHolderItsClock()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        var id8 = PyStr.Head(h.Active("Build")[0].Str("id"), 8);
        Assert.DoesNotContain("your turn on the lane", AdditionalContext(h.Post(100)));
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        var note = AdditionalContext(h.Post(100));
        Assert.Contains("1 agent(s) queued behind your Build grant " + id8, note);
        Assert.Contains("ends in 20 min", note);
        Assert.Contains("finish --id " + id8, note);
        Assert.DoesNotContain("your turn on the lane", AdditionalContext(h.Post(100)));
        h.Advance(Orchestrator.LANE_TURN - Orchestrator.LANE_TURN_WARN);
        Assert.Contains("ends in 5 min", AdditionalContext(h.Post(100)));
        h.Advance(60);
        Assert.DoesNotContain("your turn on the lane", AdditionalContext(h.Post(100)));
        Assert.Equal(2, File.ReadAllLines(h.Paths.EventsPath).Count(line => line.Contains("turn-note", StringComparison.Ordinal)));

        h.Reset();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Advance(Orchestrator.LANE_TURN + 300);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        Assert.Contains("ends in " + (Orchestrator.LANE_TURN_NOTICE / 60) + " min", AdditionalContext(h.Post(100)));
        Assert.DoesNotContain("your turn on the lane", AdditionalContext(h.Post(100)));

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(null, "hold", "on");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        Assert.DoesNotContain("your turn on the lane", AdditionalContext(h.Post(100)));
        h.Cli(null, "hold", "off");
    }

    [Fact]
    public void ARunningCommandKeepsTheGrantUntilTheHardStop()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Bash(100, BUILD);
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 60);
        h.Tick();
        Assert.Equal("active", LaneState(id8));
        h.Advance(Orchestrator.LANE_TURN_HARD_STOP);
        h.Cli(200, "heartbeat");
        h.Tick();
        Assert.NotEqual("active", LaneState(id8));
    }

    [Fact]
    public void AHolderThatIgnoresItLosesTheLaneAndIsToldWhy()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Bash(100, "echo hi");
        h.Post(100);
        h.Advance(Orchestrator.LANE_TURN + 30);
        h.Tick();
        Assert.Equal("active", LaneState(id8));
        h.Advance(Orchestrator.LANE_TURN_GRACE);
        h.Tick();
        Assert.NotEqual("active", LaneState(id8));

        var told = PyJson.Dumps(h.Post(100));
        Assert.Contains("your turn ended", told);
        Assert.Contains("acquire --kind Build", told);
    }

    [Fact]
    public void AHoldTakenInTheEditorEndsWithThatEditor()
    {
        h.Env.Proc(900, 1, "unrealeditor.exe", null, "UnrealEditor.exe C:/x/MyGame.uproject");
        h.Cli(null, "hold", "on", "--source", "editor", "--by", "someone");
        h.Tick();
        h.Advance(Orchestrator.ORPHANED_HOLD_SECONDS * 3);
        h.Tick();
        Assert.Contains("HELD", h.Cli(null, "hold", "status").Out);
        h.Env.Kill(900);
        h.Tick();
        h.Advance(Orchestrator.ORPHANED_HOLD_SECONDS - 5);
        h.Tick();
        Assert.Contains("HELD", h.Cli(null, "hold", "status").Out);
        h.Env.Proc(901, 1, "unrealeditor.exe", null, "UnrealEditor.exe C:/x/MyGame.uproject");
        h.Tick();
        h.Advance(Orchestrator.ORPHANED_HOLD_SECONDS * 2);
        h.Tick();
        Assert.Contains("HELD", h.Cli(null, "hold", "status").Out);
        h.Env.Kill(901);
        h.Tick();
        h.Advance(Orchestrator.ORPHANED_HOLD_SECONDS + 1);
        h.Tick();
        Assert.Contains("RELEASED", h.Cli(null, "hold", "status").Out);
    }

    [Fact]
    public void AHoldFromATerminalDoesNotDependOnAnyEditor()
    {
        h.Cli(null, "hold", "on", "--source", "cli", "--by", "someone");
        h.Advance(Orchestrator.ORPHANED_HOLD_SECONDS * 3);
        h.Tick();
        Assert.Contains("HELD", h.Cli(null, "hold", "status").Out);
    }

    [Fact]
    public void TheUsersHoldStopsTheClock()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Cli(null, "hold", "on");
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 60);
        h.Tick();
        Assert.Equal("active", LaneState(id8));
    }

    [Fact]
    public void TheHoldStopsTheClockAfterItEnds()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Cli(null, "hold", "on");
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 60);
        h.Cli(100, "heartbeat");
        h.Cli(200, "heartbeat");
        h.Cli(null, "hold", "off");
        h.Tick();
        Assert.Equal("active", LaneState(id8));

        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 60);
        h.Cli(100, "heartbeat");
        h.Cli(200, "heartbeat");
        h.Tick();
        Assert.NotEqual("active", LaneState(id8));
    }

    [Fact]
    public void TheSwitchTurnsTheLimitOff()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Cli(100, "config", "lane-turn", "off");
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 60);
        h.Tick();
        Assert.False(OrchHarness.Denied(h.Bash(100, BUILD)));
        Assert.Equal("active", LaneState(id8));
    }

    [Fact]
    public void ALoneCommandGrantHasNoTurn()
    {
        h.Bash(100, BUILD);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        h.Advance(Orchestrator.LANE_TURN * 2);
        using var db = h.Orch.connect();
        var command = db.QueryOne("SELECT * FROM grants WHERE implicit=1 AND state='active'");
        Assert.NotNull(command);
        Assert.Equal(0, Orchestrator.lane_turn_overrun(db, command, h.Env.Clock));
    }

    private void Registry(string status, double since)
    {
        Directory.CreateDirectory(h.Paths.ClaudeSessionsDir);
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, "100.json"), JsonSerializer.Serialize(new Dictionary<string, object> { ["pid"] = 100, ["status"] = status, ["statusUpdatedAt"] = (long)(since * 1000) }));
    }

    [Fact]
    public void AHooklessAgentStopsWhenTheRegistrySaysIdle()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        Registry("busy", h.Env.Clock);
        h.Advance(Orchestrator.STOP_GRACE * 3);
        h.Tick();
        Assert.Single(h.Active());

        Registry("idle", h.Env.Clock);
        h.Advance(Orchestrator.STOP_GRACE - 10);
        h.Tick();
        Assert.Single(h.Active());

        h.Advance(30);
        h.Tick();
        Assert.Empty(h.Active());
    }

    [Fact]
    public void WithNoRegistryEntryTheSilenceRuleStillDecides()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Advance(Orchestrator.STOP_GRACE * 3);
        h.Tick();
        Assert.Single(h.Active());
    }

    private static readonly string[] LANE_KINDS = ["PIE", "Build", "Editor", "Sync", "Test"];

    private (PyDict? Pre, PyDict? Post) EditFile(int pid, string path, string tool = "Edit")
    {
        var pre = h.RunHook(pid, "PreToolUse", new PyDict { ["tool_name"] = tool, ["tool_input"] = new PyDict { ["file_path"] = path }, ["session_id"] = "s" + pid });
        return (pre, h.Post(pid, tool, new PyDict { ["file_path"] = path }));
    }

    private static string AdditionalContext(PyDict? result)
    {
        return result?.Get("hookSpecificOutput") is PyDict output ? (string)output["additionalContext"]! : "";
    }

    private string OwnGrantId(int pid)
    {
        using var db = h.Orch.connect();
        return PyStr.Head(db.Query("SELECT id FROM grants WHERE owner=? AND state IN ('queued','active') ORDER BY seq", OrchHarness.Owner(pid))[0].Str("id"), 8);
    }

    private void QueueBehindABuild()
    {
        h.Reset();
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
    }

    [Fact]
    public void AGrantOffTheQueueWithSomeoneBehindItNeverSaysWaiting()
    {
        foreach (var kind in LANE_KINDS)
        {
            h.Reset();
            h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A: run", "--wait", "0");
            h.Cli(200, "acquire", "--kind", kind, "--purpose", "B: run", "--wait", "0");
            var id8 = OwnGrantId(200);
            h.Cli(300, "acquire", "--kind", "Build", "--purpose", "C: run", "--wait", "0");
            h.Env.Kill(100);

            var (code, output) = h.Cli(200, "acquire", "--id", id8, "--wait", "0");

            Assert.Equal(0, code);
            Assert.Contains("GRANTED", output);
            Assert.DoesNotContain("waiting", output, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EveryLaneGrantEndsOnThePlanWithItsId()
    {
        foreach (var kind in LANE_KINDS)
        {
            h.Reset();
            var (code, output) = h.Cli(100, "acquire", "--kind", kind, "--purpose", "A: run", "--wait", "0");
            var lines = output.Trim().Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            var id8 = OwnGrantId(100);

            Assert.Equal(0, code);
            Assert.StartsWith("GRANTED ", lines[0]);
            Assert.StartsWith("id=", lines[1]);
            Assert.StartsWith("PLAN: one prepared run, then finish --id " + id8, lines[^1]);
            Assert.Contains("after you release", lines[^1][..110]);
        }

        h.Reset();
        var deploy = h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "A: upload", "--wait", "0").Out;
        Assert.Contains("GRANTED", deploy);
        Assert.DoesNotContain("PLAN:", deploy);

        h.Reset();
        var pie = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: run", "--wait", "0").Out;
        Assert.Contains("TURN: 20 min", pie);
        Assert.DoesNotContain("needs thought", pie);
    }

    [Fact]
    public void ThePatchNoteSaysWhoAndWhatToDoOncePerGrantAndNeverRefuses()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: run", "--wait", "0");
        var gid = h.Active("PIE")[0].Str("id");
        Assert.Null(EditFile(100, "C:/x/harness.py").Post);

        h.RunHook(200, "UserPromptSubmit", new PyDict { ["prompt"] = "x", ["session_id"] = "s200", ["session_title"] = "Menu fix" });
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        h.Advance(420);
        var (pre, post) = EditFile(100, "C:/x/harness.py", "Write");
        var note = AdditionalContext(post);

        Assert.Null(pre);
        Assert.Contains("Menu fix (queued 7m ago)", note);
        Assert.Contains("finish --id " + PyStr.Head(gid, 8), note);
        Assert.Contains("queue again", note);
        Assert.All(note.Split('\n'), line => Assert.StartsWith("[orchestrator] ", line));
        Assert.Single(note.Split('\n'), line => line.Contains("You hold the lane", StringComparison.Ordinal));
        Assert.Null(post!.Get("decision"));
        Assert.Null(((PyDict)post["hookSpecificOutput"]!).Get("permissionDecision"));
        Assert.Equal(gid, h.Active("PIE")[0].Str("id"));
        Assert.False(OrchHarness.Denied(h.Bash(100, BUILD)));
        h.Post(100);

        Assert.Null(EditFile(100, "C:/x/Fighter.cpp").Post);
        Assert.Single(File.ReadAllLines(h.Paths.EventsPath), line => line.Contains("patch-note", StringComparison.Ordinal));

        h.Cli(100, "finish", "--id", PyStr.Head(gid, 8), "--evidence", "proven");
        using var db = h.Orch.connect();
        var evidence = db.QueryOne("SELECT evidence FROM grants WHERE id=?", gid)!.Str("evidence");
        Assert.Contains("\"patchNoted\": true", evidence);
        Assert.Contains("\"idleEvidence\": \"proven\"", evidence);
    }

    [Theory]
    [InlineData(".cpp")]
    [InlineData(".h")]
    [InlineData(".py")]
    [InlineData(".ps1")]
    [InlineData(".sh")]
    [InlineData(".js")]
    [InlineData(".CPP")]
    public void ThePatchNoteFiresForScriptsAndCpp(string extension)
    {
        QueueBehindABuild();
        Assert.Contains("You hold the lane", AdditionalContext(EditFile(100, "C:/x/thing" + extension).Post));
    }

    [Fact]
    public void OtherFilesStayQuietAndDoNotUseUpTheNote()
    {
        QueueBehindABuild();
        foreach (var extension in new[] { ".md", ".uasset", ".cs", ".json", ".hpp", ".txt", ".h.bak", "py" })
        {
            Assert.DoesNotContain("You hold the lane", AdditionalContext(EditFile(100, "C:/x/thing" + extension).Post));
        }

        Assert.Contains("You hold the lane", AdditionalContext(EditFile(100, "C:/x/thing.py", "MultiEdit").Post));
    }

    [Fact]
    public void OnlyTheHolderIsToldAndEachGrantGetsItsOwnNote()
    {
        QueueBehindABuild();
        Assert.DoesNotContain("You hold the lane", AdditionalContext(h.Post(100, "Read", new PyDict { ["file_path"] = "C:/x/harness.py" })));
        Assert.Null(EditFile(200, "C:/x/harness.py").Post);
        Assert.Contains("You hold the lane", AdditionalContext(EditFile(100, "C:/x/harness.py").Post));

        h.Env.Kill(100);
        h.Cli(200, "acquire", "--id", OwnGrantId(200), "--wait", "0");
        h.Cli(300, "acquire", "--kind", "Build", "--purpose", "C", "--wait", "0");
        Assert.Contains("You hold the lane", AdditionalContext(EditFile(200, "C:/x/harness.py").Post));
    }

    [Fact]
    public void ThePatchNoteLeavesOutWhoReleasingWouldNotHelp()
    {
        h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "Deploy", "--purpose", "B", "--wait", "0");
        Assert.Null(EditFile(100, "C:/x/harness.py").Post);

        h.Reset();
        h.Bash(100, BUILD);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        Assert.Null(EditFile(100, "C:/x/harness.py").Post);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Test", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "Test", "--purpose", "B", "--wait", "0");
        Assert.Null(EditFile(100, "C:/x/harness.py").Post);
        h.Cli(300, "acquire", "--kind", "PIE", "--purpose", "C", "--wait", "0");
        Assert.Contains("You hold the lane", AdditionalContext(EditFile(100, "C:/x/harness.py").Post));
    }

    [Fact]
    public void TheUsersHoldKeepsTheNoteForAfterIt()
    {
        QueueBehindABuild();
        h.Cli(null, "hold", "on");
        Assert.DoesNotContain("You hold the lane", AdditionalContext(EditFile(100, "C:/x/harness.py").Post));
        h.Cli(null, "hold", "off");
        Assert.Contains("You hold the lane", AdditionalContext(EditFile(100, "C:/x/harness.py").Post));
    }

    [Fact]
    public void ALongQueueNamesThreeCountsTheRestAndTheInboxStillArrives()
    {
        h.Env.Proc(400, 1, "claude.exe");
        h.Env.Proc(500, 1, "claude.exe");
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        foreach (var pid in new[] { 200, 300, 400, 500 })
        {
            h.Cli(pid, "acquire", "--kind", "PIE", "--purpose", "queued", "--wait", "0");
        }

        using (var db = h.Orch.connect())
        {
            db.Execute("INSERT INTO inbox(owner, created, text) VALUES(?, ?, ?)", OrchHarness.Owner(100), h.Env.Clock, "a message for the holder");
        }

        var note = AdditionalContext(EditFile(100, "C:/x/harness.py").Post);

        Assert.Contains(OrchHarness.Owner(400), note);
        Assert.DoesNotContain(OrchHarness.Owner(500), note);
        Assert.Contains("and 1 more behind you", note);
        Assert.Contains("a message for the holder", note);
    }
}
