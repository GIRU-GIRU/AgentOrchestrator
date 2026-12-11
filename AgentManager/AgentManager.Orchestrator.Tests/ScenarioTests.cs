using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's scenarios, check for check, against the same fake processes (claude.exe 100, 200, 300 under explorer).</summary>
public sealed class ScenarioTests : IDisposable
{
    private const string BUILD = OrchHarness.BUILD;

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private static string Owner(int pid)
    {
        return OrchHarness.Owner(pid);
    }

    private static bool Denied(PyDict? result)
    {
        return OrchHarness.Denied(result);
    }

    private static void Check(string name, bool condition, string detail = "")
    {
        Assert.True(condition, name + (detail.Length > 0 ? "  -- " + detail : ""));
    }

    [Fact]
    public void ExplicitGrantAndStopRelease()
    {
        var (code, output) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A: build", "--wait", "0");
        Check("A acquires a free lane", code == 0 && output.Contains("GRANTED"), output);
        var res = h.Bash(200, BUILD);
        Check("B is denied while A works", Denied(res));
        Check("deny names the holder and how to queue", Denied(res) && OrchHarness.Reason(res).Contains("acquire --kind Build"));
        res = h.Bash(200, "grep -rn \"Build.bat\" Source");
        Check("B grep mentioning Build.bat is not blocked", !Denied(res));
        h.Post(200);
        h.RunHook(100, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Advance(30);
        Check("A still holds within the stop grace", !Denied(null) && h.Active("Build").Count == 1);
        Check("B still denied inside the grace", Denied(h.Bash(200, BUILD)));
        h.Advance(100);
        res = h.Bash(200, BUILD);
        Check("B allowed once A stopped working", !Denied(res), OrchHarness.Dump(res));
        Check("A grant reclaimed", h.Active().All(g => g.Str("owner") != Owner(100)));
        h.Post(200);
        Check("B implicit grant released after its command", h.Active().Count == 0);
    }

    [Fact]
    public void BackgroundShellKeepsGrant()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        h.RunHook(100, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Env.Proc(101, 100, "bash.exe");
        h.Advance(10 * 60);
        Check("background shell keeps A working after Stop", Denied(h.Bash(200, BUILD)));
        h.Advance(55 * 60);
        Check("stale background shell no longer holds the lane", !Denied(h.Bash(200, BUILD)));
    }

    [Fact]
    public void DeadOwnerAndQueue()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        var (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        Check("B queued behind A", code == 3 && output.Contains("WAITING #1"), output);
        h.Env.Proc(301, 300, "bash.exe");
        (code, output) = h.Cli(300, "acquire", "--kind", "Editor", "--purpose", "C: editor", "--wait", "0");
        Check("C queued second", code == 3 && output.Contains("WAITING #2"), output);
        h.Env.Kill(100);
        (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        Check("dead owner released immediately, B granted", code == 0 && output.Contains("GRANTED"), output);
    }

    [Fact]
    public void HeadGrace()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Env.Proc(201, 200, "bash.exe");
        h.Env.Proc(301, 300, "bash.exe");
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        h.Cli(300, "acquire", "--kind", "Build", "--purpose", "C", "--wait", "0");
        h.Cli(100, "finish", "--evidence", "idle");
        var (code, output) = h.Cli(300, "acquire", "--kind", "Build", "--purpose", "C", "--wait", "0");
        Check("C cannot jump B right after the lane frees", code == 3, output);
        h.Advance(Orchestrator.HEAD_GRACE + 10);
        (code, output) = h.Cli(300, "acquire", "--kind", "Build", "--purpose", "C", "--wait", "0");
        Check("C passes a head that leaves the free lane unclaimed", code == 0, output);
    }

    [Fact]
    public void TestProcessesCleanup()
    {
        var res = h.Bash(100, "& \"C:\\UE\\UnrealEditor.exe\" \"C:\\x\\MyGame.uproject\" -server -game -NoLiveCoding");
        Check("test launch allowed", !Denied(res));
        h.Env.Proc(150, 1, "unrealeditor.exe", (long)(h.Env.Clock * 1e7) + Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH, "UnrealEditor.exe MyGame.uproject -server -game");
        h.Post(100);
        h.Tick();
        Check("test grant survives its tool call while the process runs", h.Active("Test").Count == 1);
        h.RunHook(100, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Advance(Orchestrator.STOP_GRACE + 5);
        h.Tick();
        Check("orphaned test process killed after the owner stopped", h.Env.Killed.Contains(150), string.Join(",", h.Env.Killed));
    }

    [Fact]
    public void StopHook()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        var res = h.RunHook(200, "Stop", new PyDict());
        Check("queued agent is blocked from stopping once", res is not null && PyValue.PyEquals(res.Get("decision"), "block") && ((string)res["reason"]!).Contains("queued"), OrchHarness.Dump(res));
        res = h.RunHook(200, "Stop", new PyDict { ["stop_hook_active"] = true });
        Check("second stop is allowed", res is null);
        var (_, output) = h.Cli(300, "task", "start", "Fix the thing", "--next", "build");
        res = h.RunHook(300, "Stop", new PyDict());
        Check("in-progress task blocks the stop", res is not null && ((string)res["reason"]!).Contains("Task"), OrchHarness.Dump(res));
        var tid = PyStr.SplitWhitespace(output)[1];
        h.Cli(300, "task", "block", tid, "--on", "user", "--why", "which map?");
        res = h.RunHook(300, "Stop", new PyDict());
        Check("task blocked on the user lets it stop", res is null, OrchHarness.Dump(res));
    }

    [Fact]
    public void NoWaitWhileHolding()
    {
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "B", "--wait", "0");
        h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "A deploy", "--wait", "0");
        var (code, output) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A build", "--wait", "0");
        Check("waiting while holding another grant is refused", code == 2 && output.Contains("deadlock"), output);
    }

    [Fact]
    public void RevertProtectionAndBlame()
    {
        var path = Path.Combine(h.Project, "Source", "MyGame", "Zzz.cpp");
        h.RunHook(200, "PreToolUse", new PyDict { ["tool_name"] = "Write", ["tool_input"] = new PyDict { ["file_path"] = path }, ["session_id"] = "s200" });
        h.Post(200, "Write", new PyDict { ["file_path"] = path });
        var res = h.Bash(100, "p4 revert Source/MyGame/Zzz.cpp");
        Check("revert of a live session's file refused", Denied(res), OrchHarness.Dump(res));
        res = h.Bash(100, "p4 revert //stream/main/MyGame/...");
        Check("wildcard revert refused while others edit", Denied(res));
        h.Bash(100, BUILD);
        res = h.Post(100, toolInput: new PyDict { ["command"] = BUILD }, toolResponse: new PyDict { ["stdout"] = path + "(12): error C2065: x undeclared" });
        var text = OrchHarness.Dump(res);
        Check("builder told the errors are someone else's", res is not null && text.Contains("not by you"), text);
        res = h.Post(200, "Read");
        Check("editing session gets the inbox note", res is not null && OrchHarness.Dump(res).Contains("failed on files you are editing"), OrchHarness.Dump(res));
    }

    [Fact]
    public void ResumeAdoption()
    {
        h.Cli(100, "task", "start", "Long job");
        h.RunHook(100, "PostToolUse", new PyDict { ["tool_name"] = "Read", ["tool_input"] = new PyDict(), ["session_id"] = "sess-A" });
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE tasks SET session_id='sess-A'"));
        }
        h.Env.Kill(100);
        h.Tick();
        using (var db = h.Orch.connect())
        {
            Check("task orphaned when its owner dies without SessionEnd", db.QueryOne("SELECT state FROM tasks")!.Str("state") == "orphaned");
        }
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "SessionStart", new PyDict { ["session_id"] = "sess-A" });
        using (var db = h.Orch.connect())
        {
            var row = db.QueryOne("SELECT owner, state FROM tasks")!;
            Check("resumed session adopts the task", row.Str("owner") == Owner(400) && row.Str("state") == "in_progress", row.Str("owner") + " " + row.Str("state"));
        }
    }

    [Fact]
    public void ResurrectSkipsARunningSession()
    {
        h.Cli(100, "task", "start", "Long job");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE tasks SET session_id='sess-R'"));
        }
        h.Env.Kill(100);
        h.Tick();
        h.Env.Claude = "claude.exe";
        Directory.CreateDirectory(h.Paths.ClaudeSessionsDir);
        var entry = Path.Combine(h.Paths.ClaudeSessionsDir, "500.json");
        h.Env.Proc(500, 1, "claude.exe");
        File.WriteAllText(entry, PyJson.Dumps(new PyDict { ["pid"] = 500L, ["sessionId"] = "sess-R" }));
        using (var db = h.Orch.connect())
        {
            h.Orch.resurrect(db, h.Env.TakeSnapshot());
        }
        Check("a session the user already restored is not relaunched headless", h.Env.Launches.Count == 0, h.Env.Launches.Count + " launches");
        File.Delete(entry);
        using (var db = h.Orch.connect())
        {
            h.Orch.resurrect(db, h.Env.TakeSnapshot());
        }
        Check("an orphaned session nobody runs is still relaunched", h.Env.Launches.Count == 1 && h.Env.Launches[0].Args.Contains("sess-R"),
            string.Join(" | ", h.Env.Launches.Select(l => string.Join(" ", l.Args))));
    }

    [Fact]
    public void HumanHold()
    {
        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "fix the menu layout please", ["session_id"] = "s100" });
        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "next", ["session_id"] = "s100", ["session_title"] = "Menu layout fix" });
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: verify menu", "--wait", "0");
        h.Env.Proc(201, 200, "bash.exe");
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        var feed = h.StatusFeed();
        Check("status feed names the lane holder by session title", feed["lane"] is PyDict lane && PyValue.PyEquals(lane["title"], "Menu layout fix"), PyJson.Dumps(feed.Get("lane")));
        var (code, output) = h.Cli(100, "hold", "on");
        Check("an agent cannot take the hold", code == 2 && output.Contains("only the user"), output);
        (code, output) = h.Cli(null, "hold", "on", "--reason", "tuning the menu widget", "--source", "editor");
        Check("the user takes the hold", code == 0 && output.Contains("HELD"), output);
        var res = h.Bash(100, BUILD);
        var reason = OrchHarness.Reason(res);
        Check("the lane holder is paused, not refused outright", reason.Contains("PAUSED") && reason.Contains("hold wait") && reason.Contains("stays yours"), reason);
        Check("the paused holder keeps its grant", h.Active().Select(g => g.Str("owner")).SequenceEqual([Owner(100)]));
        Check("readers still run during a hold", !Denied(h.Bash(100, "grep -rn \"Build.bat\" Source")));
        Check("-singlefile compiles still run during a hold", !Denied(h.Bash(100, BUILD + " -singlefile=\"C:/x/A.cpp\"")));
        h.Post(100);
        (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        Check("a queued agent stays queued behind the hold", code == 3 && output.Contains("has taken the editor"), output);
        (code, output) = h.Cli(300, "guard", "--operation", "PieStart");
        Check("guard refuses PIE start during a hold", code == 2 && output.Contains("taken the editor"), output);
        (code, output) = h.Cli(100, "hold", "wait", "--wait", "0");
        Check("hold wait reports the hold", code == 3 && output.Contains("STILL HELD"), output);
        feed = h.StatusFeed();
        var hold = (PyDict)feed["hold"]!;
        var agents = (List<object?>)feed["agents"]!;
        Check("status feed shows the hold and the paused agent", (bool)hold["on"]! && ((List<object?>)hold["paused"]!).Contains(Owner(100))
            && agents.Cast<PyDict>().Any(a => PyValue.PyEquals(a["owner"], Owner(100)) && (bool)a["paused"]!), PyJson.Dumps(hold));
        res = h.RunHook(100, "Stop", new PyDict());
        Check("stop hook tells a paused holder how to keep its grant", res is not null && ((string)res.Get("reason", "")!).Contains("hold wait"), OrchHarness.Dump(res));
        (code, output) = h.Cli(null, "hold", "off");
        Check("the user releases the hold", code == 0 && output.Contains("RELEASED"), output);
        res = h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "go on", ["session_id"] = "s100" });
        Check("the paused agent is told the editor is free again", res is not null && OrchHarness.Dump(res).Contains("released the editor"), OrchHarness.Dump(res));
        res = h.Bash(100, BUILD);
        Check("the holder resumes with its own grant", !Denied(res), OrchHarness.Dump(res));
        h.Post(100);
        (code, output) = h.Cli(100, "hold", "wait", "--wait", "0");
        Check("hold wait returns RELEASED once lifted", code == 0 && output.Contains("RELEASED"), output);
        h.Cli(100, "finish", "--evidence", "idle");
        (code, output) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        Check("the queue moves again after the release", code == 0 && output.Contains("GRANTED"), output);
    }

    [Fact]
    public void HoldSurvivesHolderStopping()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        h.Cli(null, "hold", "on");
        h.RunHook(100, "Stop", new PyDict { ["stop_hook_active"] = true });
        h.Advance(Orchestrator.STOP_GRACE + 5);
        h.Tick();
        Check("a holder that stops during a hold loses its grant as usual", h.Active().Count == 0);
        using (var db = h.Orch.connect())
        {
            Check("the hold outlives the reclaimed grant", Orchestrator.hold_active(db));
        }
        Check("a fresh lane command is still paused", Denied(h.Bash(200, BUILD)));
    }
}
