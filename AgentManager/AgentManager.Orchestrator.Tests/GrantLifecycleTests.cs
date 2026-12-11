using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>transfer, recover, the legacy phase commands and guard, heartbeat, finish --keep-pie and release-pie, occupants.</summary>
public sealed class GrantLifecycleTests : IDisposable
{
    private readonly OrchHarness h = new();

    public GrantLifecycleTests()
    {
        h.Env.Editor = code => code.Contains("editor_request_end_play", StringComparison.Ordinal) ? "ORCH_STOPPED" : "ORCH_PIE=0";
    }

    public void Dispose()
    {
        h.Dispose();
    }

    private void StartEditor()
    {
        h.Env.Proc(700, 1, "UnrealEditor.exe", cmd: "\"C:\\UE\\UnrealEditor.exe\" \"C:\\x\\MyGame.uproject\"");
    }

    private static string Id8(string output)
    {
        return output.Split("id=")[1][..8];
    }

    [Fact]
    public void ReorderServesTheMovedGrantFirst()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        var (_, build) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: long build", "--wait", "0");
        var (_, pie) = h.Cli(300, "acquire", "--kind", "PIE", "--purpose", "C: short run", "--wait", "0");
        var (code, moved) = h.Cli(100, "reorder", "--id", Id8(pie), "--to", "1", "--reason", "shortest first");
        Assert.Equal(0, code);
        Assert.StartsWith("MOVED ", moved);
        h.Cli(100, "finish", "--evidence", "done");
        var (buildCode, buildText) = h.Cli(200, "acquire", "--id", Id8(build), "--wait", "0");
        Assert.Equal(3, buildCode);
        Assert.Contains("WAITING #2", buildText);
        var (pieCode, pieText) = h.Cli(300, "acquire", "--id", Id8(pie), "--wait", "0");
        Assert.Equal(0, pieCode);
        Assert.Contains("GRANTED", pieText);
        Assert.Equal((2, "ORCHESTRATOR: no queued grant nosuch.\n"), h.Cli(100, "reorder", "--id", "nosuch", "--to", "1", "--reason", "x"));
    }

    [Fact]
    public void AGrantNeverReadsAsWaiting()
    {
        var (code, text) = h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: run", "--wait", "0");
        Assert.Equal(0, code);
        Assert.DoesNotContain("waiting", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TransferToAWorkingAgentOnly()
    {
        var (_, output) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A: shared build", "--wait", "0");
        Assert.Equal((2, "ORCHESTRATOR: claude:9:9 is not a live, working agent.\n"), h.Cli(100, "transfer", "--to", "claude:9:9"));
        h.Cli(200, "heartbeat");
        var (code, text) = h.Cli(100, "transfer", "--to", OrchHarness.Owner(200));
        Assert.Equal(0, code);
        Assert.StartsWith("TRANSFERRED ", text);
        Assert.Equal(OrchHarness.Owner(200), h.Active().Single().Str("owner"));
        var res = h.Post(200, "Read");
        Assert.Contains(OrchHarness.Owner(100) + " handed you its Build grant " + Id8(output) + " (\"A: shared build\")", (string)((PyDict)res!["hookSpecificOutput"]!)["additionalContext"]!);
        Assert.Equal((2, "ORCHESTRATOR: you can only transfer your own grant.\n"), h.Cli(100, "transfer", "--to", OrchHarness.Owner(200)));
    }

    [Fact]
    public void RecoverRefusesAWorkingOwner()
    {
        var (_, output) = h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "A: deploy", "--wait", "0");
        var id = Id8(output);
        var (code, text) = h.Cli(200, "recover", "--id", id);
        Assert.Equal(2, code);
        Assert.StartsWith("REFUSED: the owner " + OrchHarness.Owner(100) + " is still working (working).", text);
        (code, text) = h.Cli(200, "recover", "--id", id, "--handoff-confirmed", "--reason", "agreed in chat");
        Assert.Equal(0, code);
        Assert.StartsWith("RECOVERED ", text);
        Assert.Empty(h.Active());
        Assert.Equal((0, "Nothing to recover: that grant is already released or being released.\n"), h.Cli(200, "recover", "--id", id));
        using var db = h.Orch.connect();
        var grant = db.QueryOne("SELECT * FROM grants")!;
        Assert.Equal("reclaimed", grant.Str("phase"));
        Assert.Equal("recovered by " + OrchHarness.Owner(200) + ": agreed in chat", grant.Str("release_reason"));
    }

    [Fact]
    public void PhaseCommandsAndGuard()
    {
        Assert.Equal((0, "OK\n"), h.Cli(100, "heartbeat"));
        Assert.Equal((2, "ORCHESTRATOR: no active grant of yours.\n"), h.Cli(100, "ready"));
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        var (code, text) = h.Cli(100, "ready", "--code-evidence", "compiled", "--map", "/Game/Menu", "--editor-pid", "4242");
        Assert.Equal(0, code);
        Assert.Contains(" | PIE | ready | ", text);
        Assert.StartsWith("ALLOWED: ", h.Cli(100, "guard", "--operation", "Compile").Out);
        Assert.Contains(" | running | ", h.Cli(100, "begin").Out);
        (code, text) = h.Cli(100, "guard", "--operation", "Compile");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED: your PIE is running. Stop it, then `Tools/Orchestrator/orch.cmd prepare --id ", text);
        Assert.Contains(" | preparing | ", h.Cli(100, "prepare", "--evidence", "PIE stopped").Out);
        Assert.Equal((0, "ALLOWED: read-only inspection.\n"), h.Cli(200, "guard", "--operation", "Inspect"));
        (code, text) = h.Cli(200, "guard");
        Assert.Equal(2, code);
        Assert.StartsWith("DENIED: you hold no editor/build lane grant (held by ", text);
        using var db = h.Orch.connect();
        var grant = Orchestrator.active_grants(db).Single();
        Assert.Equal("{\"codeEvidence\": \"compiled\", \"idleEvidence\": \"PIE stopped\"}", grant.Str("evidence"));
        Assert.Equal(4242, grant.Int("editor_pid"));
        Assert.Equal("/Game/Menu", grant.Str("map"));
        Assert.Equal(1, grant.Int("pie_started"));
    }

    [Fact]
    public void FinishStopsThePieAndKeepPieHandsItToTheUser()
    {
        StartEditor();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        ThisGrantStartedPie();
        var (code, text) = h.Cli(100, "finish", "--evidence", "idle");
        Assert.Equal(0, code);
        Assert.EndsWith(" (stopped its PIE)\n", text);
        Assert.Contains(Orchestrator.PIE_STOP, h.Env.EditorCalls);

        h.Env.EditorCalls.Clear();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: stage", "--wait", "0");
        ThisGrantStartedPie();
        (_, text) = h.Cli(100, "finish", "--keep-pie");
        Assert.EndsWith(" (PIE kept for the user until your next prompt)\n", text);
        ReportPie(h.Env.Clock - 1);
        Assert.DoesNotContain(Orchestrator.PIE_STOP, h.Env.EditorCalls);
        using (var db = h.Orch.connect())
        {
            Assert.Equal(OrchHarness.Owner(100), ((PyDict)PyJson.Loads(db.MetaGet("pie_handoff")!)!)["owner"]);
        }
        var res = h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "looks good", ["session_id"] = "s100" });
        Assert.Contains("Stopped the PIE you left running for the user (finish --keep-pie)", OrchHarness.Dump(res));
        Assert.Contains(Orchestrator.PIE_STOP, h.Env.EditorCalls);
        using (var db = h.Orch.connect())
        {
            Assert.Equal("{}", db.MetaGet("pie_handoff"));
        }
    }

    [Fact]
    public void ReleasePieBelongsToTheAgentThatLeftIt()
    {
        StartEditor();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        var (code, text) = h.Cli(200, "release-pie");
        Assert.Equal(2, code);
        Assert.StartsWith("ORCHESTRATOR: the lane is held by ", text);
        ThisGrantStartedPie();
        h.Cli(100, "finish", "--keep-pie");
        Assert.Equal((2, "ORCHESTRATOR: you did not leave the running PIE behind; only its agent or the user stops it.\n"), h.Cli(200, "release-pie"));
        Assert.Equal((0, "RELEASED: stopped the PIE\n"), h.Cli(100, "release-pie"));
        h.Env.Editor = _ => "";
        Assert.Equal((0, "RELEASED: no PIE was running (or the user holds the editor)\n"), h.Cli(100, "release-pie"));
    }

    private void ThisGrantStartedPie()
    {
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE grants SET pie_started=1, started_at=acquired_at WHERE state='active'"));
    }

    private void ReportPie(double since)
    {
        var path = h.Paths.EditorReportPath(700);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, PyJson.Dumps(new PyDict { ["pid"] = 700L, ["pie"] = true, ["at"] = h.Env.Clock, ["pieSince"] = since, ["pieByInput"] = false }));
    }

    [Fact]
    public void UnregisteredBuildAndPieAreOccupants()
    {
        h.Env.Proc(800, 1, "dotnet.exe", (long)((h.Env.Clock - 30) * 1e7) + Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH, "dotnet UnrealBuildTool.dll MyGameEditor Win64 Development");
        var (code, text) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("blocked by: an unregistered UnrealBuildTool (pid 800, running 30s) - it will finish on its own", text);
        h.Env.Kill(800);
        StartEditor();
        h.Advance(Orchestrator.PIE_PROBE_TTL + 1);
        h.Env.Editor = code => "ORCH_PIE=1";
        (code, text) = h.Cli(100, "acquire", "--id", Id8(text), "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("blocked by: PIE is running in editor 700 with no grant", text);
        h.Env.Idle = Orchestrator.HUMAN_IDLE_FOR_ORPHAN_PIE + 1;
        h.Env.Editor = code => code.Contains("editor_request_end_play", StringComparison.Ordinal) ? "ORCH_STOPPED" : "ORCH_PIE=1";
        h.Orch.daemon(KeepRunningOnce());
        Assert.Contains(Orchestrator.PIE_STOP, h.Env.EditorCalls);
        Assert.Contains("pie-stop", File.ReadAllText(h.Paths.EventsPath));
    }

    private static Func<bool> KeepRunningOnce()
    {
        var runs = 0;
        return () => runs++ == 0;
    }
}
