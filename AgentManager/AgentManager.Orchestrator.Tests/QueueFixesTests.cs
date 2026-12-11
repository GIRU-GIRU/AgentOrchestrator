using Microsoft.Data.Sqlite;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's scenarios for reorder, the waiter's messages and retries, a dead waiter and a handed-over turn.</summary>
public sealed class QueueFixesTests : IDisposable
{
    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private static string IdIn(string output)
    {
        return output.Split("id=")[1][..32];
    }

    private List<string> QueueBehindAHolder()
    {
        h.Env.Proc(401, 1, "claude.exe");
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        var ids = new List<string>();
        foreach (var pid in new[] { 200, 300, 401 })
        {
            h.Env.Proc(pid * 10 + 1, pid, "bash.exe");
            ids.Add(IdIn(h.Cli(pid, "acquire", "--kind", "Build", "--purpose", "P" + pid, "--wait", "0").Out));
        }
        return ids;
    }

    private DbRow Grant(string id)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT * FROM grants WHERE id=?", id)!;
    }

    private long Position(string id)
    {
        using var db = h.Orch.connect();
        var g = db.QueryOne("SELECT * FROM grants WHERE id=?", id)!;
        return Orchestrator.queued_grants(db).TakeWhile(q => q.Str("id") != id).Count(q => Orchestrator.conflicts(Orchestrator.grant_resources(q), Orchestrator.grant_resources(g))) + 1;
    }

    private List<string> QueuedIds()
    {
        using var db = h.Orch.connect();
        return Orchestrator.queued_grants(db).Select(q => q.Str("id")).ToList();
    }

    private string Journal()
    {
        return File.ReadAllText(h.Paths.EventsPath);
    }

    private string HoldLaneWithOneWaiting()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        return PyStr.Head(h.Active("Build")[0].Str("id"), 8);
    }

    [Fact]
    public void HookMessagesTeachTheWaiterThatGoesByExitCodes()
    {
        h.Env.Proc(201, 200, "bash.exe");
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        var reason = OrchHarness.Reason(h.Bash(200, OrchHarness.BUILD));
        Assert.Contains("--until-granted", reason);
        Assert.DoesNotContain("GRANTED", reason);

        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        h.Env.Kill(201);
        reason = OrchHarness.Reason(h.Bash(200, OrchHarness.BUILD));
        Assert.Contains("--until-granted", reason);
        Assert.DoesNotContain("GRANTED", reason);

        var stop = OrchHarness.Dump(h.RunHook(200, "Stop", new PyDict { ["session_id"] = "s200" }));
        Assert.Contains("--until-granted", stop);
        Assert.DoesNotContain("GRANTED", stop);

        var brief = OrchHarness.Dump(h.RunHook(300, "SessionStart", new PyDict { ["session_id"] = "s300" }));
        Assert.Contains("--until-granted", brief);
        Assert.DoesNotContain("GRANTED", brief);
    }

    [Fact]
    public void ANoOpReorderChangesNothing()
    {
        var ids = QueueBehindAHolder();
        h.Cli(100, "finish", "--evidence", "done");
        h.Tick();
        var since = Grant(ids[0]).Real("claimable_since");
        Assert.True(since > 0);
        h.Advance(Orchestrator.HEAD_GRACE + 10);

        var (code, output) = h.Cli(100, "reorder", "--id", PyStr.Head(ids[0], 8), "--to", "1", "--reason", "no-op");
        Assert.Equal(0, code);
        Assert.Contains("already there", output);
        Assert.Equal(since, Grant(ids[0]).Real("claimable_since"));
        Assert.DoesNotContain("no-op", Journal());

        (code, output) = h.Cli(300, "acquire", "--id", PyStr.Head(ids[1], 8), "--wait", "0");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", output);
    }

    [Fact]
    public void ARealReorderOnlyResetsTheMovedRow()
    {
        var ids = QueueBehindAHolder();
        h.Cli(100, "finish", "--evidence", "done");
        h.Tick();
        var since = Grant(ids[0]).Real("claimable_since");

        var (code, output) = h.Cli(100, "reorder", "--id", PyStr.Head(ids[2], 8), "--to", "2", "--reason", "behind the head");
        Assert.Equal(0, code);
        Assert.DoesNotContain("already", output);
        Assert.Equal([ids[0], ids[2], ids[1]], QueuedIds());
        Assert.Equal(since, Grant(ids[0]).Real("claimable_since"));
    }

    [Fact]
    public void ReorderCountsWhatQueuePositionCounts()
    {
        h.Env.Proc(500, 1, "claude.exe");
        h.Env.Proc(600, 1, "claude.exe");
        h.Cli(500, "acquire", "--kind", "Deploy", "--purpose", "holds deploy", "--wait", "0", "--keep-processes");
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "holds the lane", "--wait", "0");
        var deploy = IdIn(h.Cli(600, "acquire", "--kind", "Deploy", "--purpose", "queued deploy", "--wait", "0", "--keep-processes").Out);
        var longJob = IdIn(h.Cli(200, "acquire", "--kind", "Build", "--purpose", "long", "--wait", "0").Out);
        var shortJob = IdIn(h.Cli(300, "acquire", "--kind", "PIE", "--purpose", "short", "--wait", "0").Out);
        var id8 = PyStr.Head(shortJob, 8);

        var (code, output) = h.Cli(100, "reorder", "--id", id8, "--to", "2", "--reason", "already second on the lane");
        Assert.Equal(0, code);
        Assert.Contains("already there", output);
        Assert.Equal(2, Position(shortJob));

        (code, output) = h.Cli(100, "reorder", "--id", id8, "--to", "1", "--reason", "shortest first");
        Assert.Equal(0, code);
        Assert.Contains("to #1", output);
        Assert.Equal(1, Position(shortJob));
        Assert.Equal(2, Position(longJob));
        Assert.Equal(deploy, QueuedIds()[0]);
        Assert.Equal(1, Position(deploy));

        output = h.Cli(100, "reorder", "--id", id8, "--to", "9", "--reason", "past the end").Out;
        Assert.Contains("to #2", output);
        Assert.Equal(2, Position(shortJob));
    }

    [Fact]
    public void ReorderRefusesAnAmbiguousPrefix()
    {
        var ids = QueueBehindAHolder();
        using (var db = h.Orch.connect())
        {
            db.Execute("UPDATE grants SET id='abcd' || substr(id, 5) WHERE id IN (?, ?)", ids[0], ids[1]);
        }
        var (code, output) = h.Cli(100, "reorder", "--id", "abcd", "--to", "3", "--reason", "which one?");
        Assert.Equal(2, code);
        Assert.Contains("matches 2", output);
        Assert.Equal(new[] { ids[0][4..], ids[1][4..] }, QueuedIds().Take(2).Select(id => id[4..]));
    }

    [Fact]
    public void ADeadWaiterDoesNotEndATurn()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Advance(Orchestrator.LANE_TURN + Orchestrator.LANE_TURN_GRACE + 30);
        h.Env.Kill(200);
        h.Tick();
        Assert.Equal("Build", Assert.Single(h.Active()).Str("kind"));
        Assert.Equal("active", h.Active()[0].Str("state"));
        Assert.StartsWith(id8, h.Active()[0].Str("id"));
        Assert.Empty(QueuedIds());
        Assert.False(OrchHarness.Denied(h.Bash(100, OrchHarness.BUILD)));
    }

    [Fact]
    public void ATransferStartsAFreshTurn()
    {
        var id8 = HoldLaneWithOneWaiting();
        h.Advance(Orchestrator.LANE_TURN + 60);
        h.Cli(300, "heartbeat");
        h.Cli(200, "heartbeat");
        var (code, output) = h.Cli(100, "transfer", "--id", id8, "--to", OrchHarness.Owner(300));
        Assert.Equal(0, code);
        Assert.Contains("TRANSFERRED", output);

        Assert.False(OrchHarness.Denied(h.Bash(300, OrchHarness.BUILD)));
        h.Post(300);
        h.Advance(Orchestrator.LANE_TURN - 60);
        h.Cli(200, "heartbeat");
        Assert.False(OrchHarness.Denied(h.Bash(300, OrchHarness.BUILD)));
        h.Post(300);
        h.Advance(120);
        h.Cli(200, "heartbeat");
        Assert.True(OrchHarness.Denied(h.Bash(300, OrchHarness.BUILD)));
    }

    [Fact]
    public void AQueuedGrantStaysUngrantedWhenHandedOver()
    {
        var ids = QueueBehindAHolder();
        h.Cli(200, "transfer", "--id", PyStr.Head(ids[0], 8), "--to", OrchHarness.Owner(300));
        Assert.Equal(0, Grant(ids[0]).Real("acquired_at"));
        Assert.Equal(OrchHarness.Owner(300), Grant(ids[0]).Str("owner"));
    }

    [Fact]
    public void ALockedDatabaseDoesNotEndTheWaiter()
    {
        h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "A", "--wait", "0", "--keep-processes");
        var id = IdIn(h.Cli(200, "acquire", "--kind", "Deploy", "--purpose", "B", "--wait", "0", "--keep-processes").Out);
        h.Env.Kill(100);
        h.Env.LockedSnapshots = 3;

        var (code, output) = h.Cli(200, "acquire", "--id", PyStr.Head(id, 8), "--until-granted");
        Assert.Equal(0, code);
        Assert.Contains("GRANTED", output);
        Assert.Equal(0, h.Env.LockedSnapshots);
        Assert.Contains("a waiter retries: database is locked", Journal());
        Assert.Equal("Deploy", Grant(id).Str("kind"));
    }

    [Fact]
    public void AForegroundAcquireStillReportsALockedDatabase()
    {
        h.Env.LockedSnapshots = 1;
        Assert.Throws<SqliteException>(() => h.Cli(200, "acquire", "--kind", "Deploy", "--purpose", "B", "--wait", "0", "--keep-processes"));
    }

    [Fact]
    public void AnyOtherDatabaseErrorIsNotRetriedForEver()
    {
        h.Env.LockedSnapshots = 1;
        h.Env.SnapshotErrorCode = 1;
        Assert.Throws<SqliteException>(() => h.Cli(200, "acquire", "--kind", "Deploy", "--purpose", "B", "--until-granted", "--keep-processes"));
    }
}
