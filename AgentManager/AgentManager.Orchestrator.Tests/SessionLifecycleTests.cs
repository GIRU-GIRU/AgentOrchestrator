using System.Globalization;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// The hook events that end or pause a session (orch.py hook 1614-1626) and the owner states they lead to (owner_state 485-513):
/// SessionEnd parking and orphaning, the permission Notification and the user-wait tools, hung tools. Every expected
/// summary is what orch.py printed for the same steps (Goldens/PythonGoldens.cs, frozen).
/// </summary>
public sealed class SessionLifecycleTests : IDisposable
{
    private const double START = 1_900_000_000.0;

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    public static TheoryData<string?, string> SessionEndCases()
    {
        var data = new TheoryData<string?, string>();
        foreach (var (reason, summary) in PythonGoldens.SESSION_END)
        {
            data.Add(reason, summary);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SessionEndCases))]
    public void SessionEndParksOnADeliberateEndAndOrphansOtherwise(string? reason, string expected)
    {
        var ids = new List<string>();
        foreach (var title in new[] { "in progress", "blocked on user", "blocked on agent", "done" })
        {
            ids.Add(PyStr.SplitWhitespace(h.Cli(100, "task", "start", title).Out)[1]);
        }
        h.Cli(100, "task", "block", ids[1], "--on", "user", "--why", "which map?");
        h.Cli(100, "task", "block", ids[2], "--on", "agent", "--why", "waiting on B");
        h.Cli(100, "task", "done", ids[3], "--evidence", "shipped");
        h.Cli(200, "task", "start", "someone else");
        h.Advance(11);
        var payload = new PyDict { ["session_id"] = "s100" };
        if (reason is not null)
        {
            payload["reason"] = reason;
        }

        h.RunHook(100, "SessionEnd", payload);

        using var db = h.Orch.connect();
        var tasks = string.Join(' ', db.Query("SELECT * FROM tasks ORDER BY created, title").Select(r =>
            r.Str("title").Replace(' ', '_') + "=" + r.Str("state") + (r.Real("orphaned_at") != 0 ? "@" + G(r.Real("orphaned_at") - START) : "")));
        var o = Orchestrator.get_owner(db, OrchHarness.Owner(100))!;
        var summary = tasks + " | ended=" + o.Int("ended") + " reason=" + o.Str("ended_reason") + " in_turn=" + o.Int("in_turn")
            + " stopped=" + G(o.Real("stopped_at") - START) + " state=" + h.Orch.owner_state(o, h.Env.TakeSnapshot());
        Assert.Equal(expected, summary);
    }

    [Fact]
    public void SessionEndReclaimsTheGrantAndTheNextSessionStartTellsTheAgent()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        h.RunHook(100, "SessionEnd", new PyDict { ["reason"] = "clear", ["session_id"] = "s100" });
        string grant;
        string id8;
        using (var db = h.Orch.connect())
        {
            var g = db.QueryOne("SELECT * FROM grants")!;
            grant = g.Str("state") + "/" + g.Str("phase") + "/" + g.Str("release_reason");
            id8 = g.Str("id")[..8];
        }
        var brief = (string)((PyDict)h.RunHook(100, "SessionStart", new PyDict { ["session_id"] = "s100" })!["hookSpecificOutput"]!)["additionalContext"]!;
        var summary = grant + " | after SessionStart: " + State(100) + " | brief: " + brief.Split('\n')[^1].Replace(id8, "{id8}");
        Assert.Equal(PythonGoldens.SESSION_END_GRANT, summary);
    }

    [Fact]
    public void PermissionNotificationAndUserWaitToolsMakeTheOwnerWaitingUser()
    {
        var steps = new List<string>();
        void Note(string label)
        {
            using var db = h.Orch.connect();
            var o = Orchestrator.get_owner(db, OrchHarness.Owner(100))!;
            var since = o.Real("user_wait_since");
            steps.Add(label + ": wait=" + (since != 0 ? G(since - START) : "-1") + " state=" + h.Orch.owner_state(o, h.Env.TakeSnapshot()));
        }

        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "go", ["session_id"] = "s100" });
        Note("prompt");
        h.Advance(10);
        h.RunHook(100, "Notification", new PyDict { ["notification_type"] = "permission_prompt", ["message"] = "Claude needs your permission to use Bash", ["session_id"] = "s100" });
        Note("permission");
        h.Advance(Orchestrator.USER_WAIT);
        Note("at USER_WAIT");
        h.Advance(1);
        Note("past USER_WAIT");
        h.RunHook(100, "Notification", new PyDict { ["notification_type"] = "permission_prompt", ["message"] = "again", ["session_id"] = "s100" });
        Note("second permission");
        h.Post(100);
        Note("post");
        h.RunHook(100, "Notification", new PyDict { ["notification_type"] = "idle_prompt", ["message"] = "Claude is waiting for your input", ["session_id"] = "s100" });
        Note("idle notification");
        h.Advance(5);
        h.RunHook(100, "Notification", new PyDict { ["message"] = "PERMISSION needed", ["session_id"] = "s100" });
        Note("message only");
        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "yes", ["session_id"] = "s100" });
        Note("prompt clears");
        h.Advance(5);
        h.RunHook(100, "PreToolUse", new PyDict { ["tool_name"] = "AskUserQuestion", ["tool_input"] = new PyDict { ["questions"] = new List<object?>() }, ["session_id"] = "s100" });
        Note("ask");
        h.Advance(Orchestrator.USER_WAIT + 1);
        Note("ask past USER_WAIT");
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A", "--wait", "0");
        Note("acquire");
        h.Tick();
        using (var db = h.Orch.connect())
        {
            steps.Add("grant: " + string.Join(' ', db.Query("SELECT * FROM grants").Select(g => g.Str("state") + "/" + g.Str("release_reason"))));
        }
        var waiting = ((List<object?>)h.StatusFeed()["agents"]!).Cast<PyDict>().Where(a => PyValue.PyEquals(a["owner"], OrchHarness.Owner(100)))
            .Select(a => (bool)a["waitingOnUser"]! ? "True" : "False");
        steps.Add("feed: waitingOnUser=[" + string.Join(", ", waiting) + "]");

        Assert.Equal(PythonGoldens.USER_WAIT, steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AToolOpenLongerThanHungToolIsNoLongerBusyUnlessAShellRuns(bool shell)
    {
        if (shell)
        {
            h.Env.Proc(101, 100, "bash.exe");
        }
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: pie", "--wait", "0");
        h.Bash(100, "grep -rn foo Source");
        h.Advance(Orchestrator.HUNG_TOOL - 1);
        var before = State(100);
        h.Advance(1);
        var at = State(100);
        h.Tick();
        string grants;
        using (var db = h.Orch.connect())
        {
            grants = string.Join(' ', db.Query("SELECT * FROM grants").Select(g => g.Str("state") + "/" + g.Str("release_reason")));
        }

        Assert.Equal(PythonGoldens.HUNG.Single(x => x.Shell == shell).Summary, "before=" + before + " at=" + at + " grant=" + grants);
    }

    private string State(int pid)
    {
        using var db = h.Orch.connect();
        return h.Orch.owner_state(Orchestrator.get_owner(db, OrchHarness.Owner(pid)), h.Env.TakeSnapshot());
    }

    /// <summary>'%g' % value for the whole-second offsets these scenarios produce.</summary>
    private static string G(double value)
    {
        return value == Math.Floor(value) && Math.Abs(value) < 1e6 ? ((long)value).ToString(CultureInfo.InvariantCulture) : value.ToString("G6", CultureInfo.InvariantCulture);
    }
}
