using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's p4 scenarios: the implicit P4 mutex lasts while p4 runs, and a lane release waits out a p4 that changes the workspace.</summary>
public sealed class P4MutexTests : IDisposable
{
    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private PyDict? ChainedP4(int pid = 100)
    {
        var result = h.Bash(pid, "p4 edit Source/A.cpp && python long_test.py");
        h.Env.Proc(pid + 1, pid, "bash.exe");
        h.Env.Proc(pid + 2, pid + 1, "p4.exe", cmd: "p4 edit Source/A.cpp");
        return result;
    }

    private string GrantState(string id)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT state FROM grants WHERE id=?", id)!.Str("state");
    }

    private string Journal()
    {
        return File.ReadAllText(h.Paths.EventsPath);
    }

    [Fact]
    public void AChainedP4HoldsTheMutexOnlyWhileP4Runs()
    {
        Assert.False(OrchHarness.Denied(ChainedP4()));
        Assert.Single(h.Active("P4"));
        h.Advance(Orchestrator.P4_IDLE * 3);
        h.Tick();
        Assert.Single(h.Active("P4"));

        var started = h.Env.Clock;
        Assert.True(OrchHarness.Denied(h.Bash(200, "p4 edit Source/B.cpp")));
        Assert.True(h.Env.Clock - started >= Orchestrator.P4_WAIT);

        h.Env.Kill(102);
        started = h.Env.Clock;
        Assert.False(OrchHarness.Denied(h.Bash(200, "p4 edit Source/B.cpp")));
        Assert.True(h.Env.Clock - started <= Orchestrator.P4_IDLE + 4);
        Assert.Equal(OrchHarness.Owner(200), Assert.Single(h.Active("P4")).Str("owner"));
        Assert.Contains("no p4 ran under its owner", Journal());
        h.Post(200);

        using (var db = h.Orch.connect())
        {
            Assert.Equal(1, Orchestrator.get_owner(db, OrchHarness.Owner(100))!.Int("open_tools"));
        }
        h.Post(100);
        Assert.Empty(h.Active());
    }

    [Fact]
    public void AShortGapBetweenP4CommandsKeepsTheMutex()
    {
        ChainedP4();
        h.Env.Kill(102);
        h.Advance(Orchestrator.P4_IDLE - 5);
        h.Tick();
        Assert.Single(h.Active("P4"));
        h.Env.Proc(103, 101, "p4.exe", cmd: "p4 add Source/B.cpp");
        h.Advance(Orchestrator.P4_IDLE);
        h.Tick();
        Assert.Single(h.Active("P4"));
        h.Env.Kill(103);
        h.Advance(Orchestrator.P4_IDLE);
        h.Tick();
        Assert.Empty(h.Active("P4"));
    }

    [Fact]
    public void AP4UnderAnotherAgentDoesNotKeepTheMutex()
    {
        ChainedP4();
        h.Env.Kill(102);
        h.Env.Proc(201, 200, "bash.exe");
        h.Env.Proc(202, 201, "p4.exe", cmd: "p4 opened");
        h.Advance(Orchestrator.P4_IDLE);
        h.Tick();
        Assert.Empty(h.Active("P4"));
    }

    [Fact]
    public void ABackgroundP4KeepsTheMutexWhileItRuns()
    {
        h.Bash(100, "p4 submit -c 5", new PyDict { ["run_in_background"] = true });
        h.Env.Proc(101, 100, "bash.exe");
        h.Env.Proc(102, 101, "p4.exe", cmd: "p4 submit -c 5");
        h.Post(100);
        h.Advance(30);
        h.Tick();
        Assert.Single(h.Active("P4"));
        h.Env.Kill(102);
        h.Advance(Orchestrator.P4_IDLE);
        h.Tick();
        Assert.Empty(h.Active("P4"));
    }

    [Fact]
    public void TheIdleWindowIsOnlyForImplicitP4()
    {
        h.Bash(100, "p4 sync //stream/... && python long_test.py");
        h.Advance(Orchestrator.P4_IDLE * 3);
        h.Tick();
        Assert.Single(h.Active("Sync"));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\Perforce\\p4.exe\" sync //stream/main/...", "p4-sync")]
    [InlineData("p4 -c ws_MyGame sync", "p4-sync")]
    [InlineData("p4.exe unshelve -s 5", "p4-sync")]
    [InlineData("p4 revert Source/A.cpp", "p4-sync")]
    [InlineData("p4 sync -n //stream/...", null)]
    [InlineData("p4 revert -a Source/...", null)]
    [InlineData("p4 edit Source/A.cpp", null)]
    [InlineData("p4 submit -c 5", null)]
    [InlineData("p4 opened", null)]
    [InlineData("", null)]
    public void P4ProcessesAreTrackedByVerb(string cmd, string? expected)
    {
        Assert.Equal(expected, UnrealProcesses.Kind("p4.exe", cmd, h.Orch.Paths.Info));
    }

    [Fact]
    public void KillingAP4ByPidIsNotAnEditorCommand()
    {
        h.Env.Proc(50, 1, "p4.exe", cmd: "p4 sync");
        Assert.False(OrchHarness.Denied(h.Bash(100, "taskkill /PID 50 /F")));
        Assert.Empty(h.Active());
    }

    [Fact]
    public void AReleaseWaitsOutARunningP4Sync()
    {
        h.Cli(100, "acquire", "--kind", "Sync", "--purpose", "A: pull latest", "--wait", "0");
        var id = h.Active("Sync")[0].Str("id");
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        h.Bash(100, "p4 sync //stream/...");
        h.Env.Proc(101, 100, "bash.exe");
        h.Env.Proc(102, 101, "p4.exe", cmd: "p4 sync //stream/...");
        h.Tick();
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_HARD_STOP + 60);
        h.Cli(200, "heartbeat");
        h.Tick();
        Assert.Equal("releasing", GrantState(id));

        var (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        Assert.Equal(3, code);
        Assert.Contains("WAITING", output);

        h.Env.Kill(102);
        h.Cli(200, "heartbeat");
        (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", output);
        Assert.Equal("done", GrantState(id));
    }

    [Fact]
    public void APlainFinishWaitsOutARunningP4Sync()
    {
        h.Cli(100, "acquire", "--kind", "Sync", "--purpose", "A", "--wait", "0");
        var id = h.Active("Sync")[0].Str("id");
        h.Env.Proc(101, 100, "bash.exe");
        h.Env.Proc(102, 101, "p4.exe", cmd: "p4 sync //stream/...");
        h.Tick();
        var (code, output) = h.Cli(100, "finish", "--id", PyStr.Head(id, 8), "--evidence", "left it running");
        Assert.Equal(0, code);
        Assert.Contains("FINISHED", output);
        Assert.Equal("releasing", GrantState(id));
        h.Env.Kill(102);
        h.Tick();
        Assert.Equal("done", GrantState(id));
    }

    [Fact]
    public void ABackgroundP4SyncKeepsItsImplicitGrant()
    {
        h.Bash(100, "p4 sync //stream/...", new PyDict { ["run_in_background"] = true });
        h.Env.Proc(101, 100, "bash.exe");
        h.Env.Proc(102, 101, "p4.exe", cmd: "p4 sync //stream/...");
        h.Post(100);
        h.Tick();
        h.Advance(60);
        h.Tick();
        Assert.Single(h.Active("Sync"));
        h.Env.Kill(102);
        h.Advance(5);
        h.Tick();
        Assert.Empty(h.Active());
    }
}
