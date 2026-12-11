using System.Globalization;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// What the orchestrator starts on its own: the background daemon (ensure_daemon, orch.py 1401-1418) and the headless relaunch
/// of a session that died mid-task (resurrect and running_sessions, 1218-1283). Arguments, working folder, creation flags and
/// the log are what orch.py passed to Popen for the same state, with orch.exe where orch.py started pythonw.exe + orch.py.
/// The daemon also exits when its exe or the installed one changes, and clears old run copies.
/// </summary>
public sealed class LaunchTests : IDisposable
{
    private const double START = 1_900_000_000.0;

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    [Fact]
    public void TheDaemonIsStartedDetachedAndRetriedWithoutBreakaway()
    {
        h.Env.Vars.Remove("ORCH_NO_DAEMON");
        h.Env.FailingLaunches = 1;

        Assert.Equal(0, h.Cli(null, "status").Code);

        Assert.Equal(PythonGoldens.ENSURE_DAEMON.Select(x => x.Flags), h.Env.Launches.Select(l => (long)l.Flags));
        Assert.All(h.Env.Launches, l =>
        {
            Assert.Equal(new[] { h.Env.Exe, "daemon" }, l.Args);
            Assert.Equal(h.Project, l.Cwd);
            Assert.Null(l.Output);
        });
        Assert.All(PythonGoldens.ENSURE_DAEMON, x => Assert.True(x.Verb == "daemon" && x.DetachedStdio));
    }

    private int RunDaemon(int most)
    {
        var rounds = 0;
        h.Orch.daemon(() => rounds++ < most);
        return rounds;
    }

    [Fact]
    public void TheDaemonExitsWhenTheInstalledExeChanges()
    {
        h.Env.FileTimes[h.Paths.ShippedExe] = 1;
        h.Env.DuringSleep = _ => h.Env.FileTimes[h.Paths.ShippedExe] = 2;
        Assert.Equal(1, RunDaemon(5));
        Assert.Contains("code changed; exiting", File.ReadAllText(h.Paths.EventsPath));

        h.Reset();
        h.Env.DuringSleep = null;
        h.Env.FileTimes[h.Paths.ShippedExe] = null;
        Assert.Equal(6, RunDaemon(5));
    }

    [Fact]
    public void ADaemonRunFromACopyRemovesTheOldCopiesOnly()
    {
        var own = Path.Combine(h.Paths.RunDir, "v3");
        string Copy(string name, double age)
        {
            var folder = Path.Combine(h.Paths.RunDir, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "orch.exe"), "");
            Directory.SetLastWriteTimeUtc(folder, DateTime.UnixEpoch.AddSeconds(h.Env.Clock - age));
            return folder;
        }
        var old = Copy("v1", Orchestrator.RUN_COPY_KEEP_SECONDS + 60);
        var recent = Copy("v2", 60);
        Copy("v3", Orchestrator.RUN_COPY_KEEP_SECONDS + 60);
        var running = Copy("v0", Orchestrator.RUN_COPY_KEEP_SECONDS + 60);
        using (File.OpenRead(Path.Combine(running, "orch.exe")))
        {
            h.Env.Exe = Path.Combine(own, "orch.exe");
            RunDaemon(0);
        }
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(own));
        Assert.True(Directory.Exists(running));
        Assert.Contains("removed old run copy v1", File.ReadAllText(h.Paths.EventsPath));

        h.Env.Exe = @"C:\fake\orch.exe";
        RunDaemon(0);
        Assert.True(Directory.Exists(running));
    }

    [Fact]
    public void ALaunchThatFailsBothWaysIsNotAnError()
    {
        h.Env.Vars.Remove("ORCH_NO_DAEMON");
        h.Env.FailingLaunches = 2;
        var (code, output) = h.Cli(null, "status");
        Assert.Equal(0, code);
        Assert.StartsWith("ORCHESTRATOR status", output);
        Assert.Equal(2, h.Env.Launches.Count);
    }

    [Fact]
    public void ALiveRecordedDaemonIsLeftAloneAndAReusedPidIsNot()
    {
        h.Env.Vars.Remove("ORCH_NO_DAEMON");
        using (var db = h.Orch.connect())
        {
            db.Tx(() =>
            {
                db.MetaSet("daemon_pid", "1");
                db.MetaSet("daemon_ticks", "10");
            });
        }
        h.Cli(null, "status");
        Assert.Empty(h.Env.Launches);

        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.MetaSet("daemon_ticks", "11"));
        }
        h.Cli(null, "status");
        Assert.Single(h.Env.Launches);
    }

    [Fact]
    public void AnOwnerCommandChecksTheDaemonBeforeAndAfterAndAHookOnceAfter()
    {
        h.Env.Vars.Remove("ORCH_NO_DAEMON");
        h.Cli(100, "heartbeat");
        Assert.Equal(2, h.Env.Launches.Count);
        h.Env.Launches.Clear();
        h.Post(100, "Read");
        Assert.Single(h.Env.Launches);
        h.Env.Launches.Clear();
        h.Env.Vars["ORCH_NO_DAEMON"] = "1";
        h.Cli(100, "heartbeat");
        Assert.Empty(h.Env.Launches);
    }

    [Fact]
    public void AnOrphanedTaskIsRelaunchedHeadlessWithItsNotes()
    {
        var tid = OrphanTask("Long job", "rebuild the menu widget", "sess-R", "half done", "Source/A.cpp");
        h.Env.Claude = @"C:\fake\claude.exe";

        Resurrect();

        var launch = Assert.Single(h.Env.Launches);
        Assert.Equal(PythonGoldens.RESURRECT_ARGS.Select(a => a.Replace("{tid}", tid)), launch.Args);
        Assert.Equal(PythonGoldens.RESURRECT_FLAGS, (long)launch.Flags);
        Assert.Equal(h.Project, launch.Cwd);
        Assert.Equal(PyPath.Join(h.Paths.StateDir, PythonGoldens.RESURRECT_LOG.Replace("{tid}", tid)), launch.Output);
        Assert.True(Directory.Exists(h.Paths.ResumeDir));
        using (var db = h.Orch.connect())
        {
            var task = db.QueryOne("SELECT state, resume_count, resumed_at FROM tasks")!;
            Assert.Equal(PythonGoldens.RESURRECT_TASK, task.Str("state") + " " + task.Int("resume_count") + " " + ((long)(task.Real("resumed_at") - START)).ToString(CultureInfo.InvariantCulture));
        }
        Assert.Equal(PythonGoldens.RESURRECT_JOURNAL.Replace("{tid}", tid).Replace("{resume}", h.Paths.ResumeDir), File.ReadAllLines(h.Paths.EventsPath)[^1]);

        Resurrect();
        Assert.Single(h.Env.Launches);
    }

    [Fact]
    public void ASessionClaudeIsRunningIsSkippedForTheNextOrphan()
    {
        OrphanTask("Older job", "", "sess-old", "", "");
        h.Advance(60);
        OrphanTask("Newer job", "", "sess-new", "", "", pid: 200);
        h.Env.Claude = "claude.exe";
        Directory.CreateDirectory(h.Paths.ClaudeSessionsDir);
        h.Env.Proc(500, 1, "claude.exe");
        Register("500.json", new PyDict { ["pid"] = 500L, ["sessionId"] = "sess-new" });
        Register("501.json", new PyDict { ["pid"] = 501L, ["sessionId"] = "sess-old" });
        Register("502.json", new PyDict { ["pid"] = "500", ["sessionId"] = "sess-old" });
        Register("503.json", new PyDict { ["pid"] = 500L, ["sessionId"] = "" });
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, "504.json"), "{not json");
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, "500.txt"), PyJson.Dumps(new PyDict { ["pid"] = 500L, ["sessionId"] = "sess-old" }));

        Resurrect();

        var launch = Assert.Single(h.Env.Launches);
        Assert.Equal("sess-old", launch.Args[3]);
    }

    [Fact]
    public void ResurrectionRespectsItsLimits()
    {
        OrphanTask("Job", "", "sess-A", "", "");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.MetaSet("resurrect", "off"));
        }
        h.Env.Claude = "claude.exe";
        Resurrect();
        Assert.Empty(h.Env.Launches);

        h.Cli(null, "config", "resurrect", "on");
        h.Env.Claude = null;
        Resurrect();
        Assert.Empty(h.Env.Launches);

        h.Env.Claude = "claude.exe";
        h.Env.FailingLaunches = 1;
        Resurrect();
        using (var db = h.Orch.connect())
        {
            Assert.Equal("orphaned 0", TaskState(db));
        }
        Assert.Contains(": launch failed: ", File.ReadAllLines(h.Paths.EventsPath)[^1]);

        Resurrect();
        Assert.EndsWith("-1.log", h.Env.Launches[^1].Output);
        h.Advance(Orchestrator.RESUME_CLAIM_WINDOW + 1);
        h.Tick();
        using (var db = h.Orch.connect())
        {
            Assert.Equal("orphaned 1", TaskState(db));
        }
        Assert.EndsWith(": the relaunched session never reported in", File.ReadAllLines(h.Paths.EventsPath)[^1]);
        Resurrect();
        Assert.EndsWith("-2.log", h.Env.Launches[^1].Output);
        h.Advance(Orchestrator.RESUME_CLAIM_WINDOW + 1);
        h.Tick();
        var launches = h.Env.Launches.Count;
        Resurrect();
        Assert.Equal(launches, h.Env.Launches.Count);
    }

    [Fact]
    public void AnOrphanOlderThanTheMaximumAgeIsLeft()
    {
        OrphanTask("Job", "", "sess-A", "", "");
        h.Env.Claude = "claude.exe";
        h.Advance(Orchestrator.RESUME_TASK_MAX_AGE + 1);
        Resurrect();
        Assert.Empty(h.Env.Launches);
    }

    private string OrphanTask(string title, string next, string session, string handoff, string files, int pid = 100)
    {
        var args = next.Length > 0 ? new[] { "task", "start", title, "--next", next } : ["task", "start", title];
        var tid = PyStr.SplitWhitespace(h.Cli(pid, args).Out)[1];
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE tasks SET session_id=?, handoff=?, files=? WHERE id LIKE ?", session, handoff, files, tid + "%"));
        }
        h.Env.Kill(pid);
        h.Tick();
        return tid;
    }

    private void Register(string name, PyDict entry)
    {
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, name), PyJson.Dumps(entry));
    }

    private void Resurrect()
    {
        using var db = h.Orch.connect();
        h.Orch.resurrect(db, h.Env.TakeSnapshot());
    }

    private static string TaskState(Core.OrchDb db)
    {
        var task = db.QueryOne("SELECT state, resume_count FROM tasks")!;
        return task.Str("state") + " " + task.Int("resume_count");
    }
}
