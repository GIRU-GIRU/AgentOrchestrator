using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's test_feed_* and title scenarios, check for check: what the editor panel is fed so it can stay thin.</summary>
public sealed class FeedFieldsTests : IDisposable
{
    private const string EDITOR = "UnrealEditor.exe C:/x/MyGame.uproject";

    private const string TOOL = "dotnet UnrealBuildTool.dll MyGameEditor Win64 Development";

    private const string REMOTE_PYTHON = "python Tools/Orchestrator/tools/ue_python.py step.py";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private PyDict Feed()
    {
        h.Tick();
        return h.StatusFeed();
    }

    private static List<PyDict> Items(object? list)
    {
        return ((List<object?>)list!).Cast<PyDict>().ToList();
    }

    private static PyDict? Task(PyDict feed, string title)
    {
        return Items(feed["tasks"]).FirstOrDefault(t => (string)t["title"]! == title);
    }

    private string Title(int pid)
    {
        using var db = h.Orch.connect();
        return Orchestrator.get_owner(db, OrchHarness.Owner(pid))!.Str("title");
    }

    private void Refresh(Dictionary<string, Orchestrator.TranscriptTitles>? seen = null)
    {
        using var db = h.Orch.connect();
        h.Orch.refresh_titles(db, h.Env.TakeSnapshot(), seen ?? []);
    }

    private string TranscriptFile(params PyDict[] entries)
    {
        var folder = Directory.CreateDirectory(Path.Combine(h.Project, "transcript_" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var path = Path.Combine(folder, "session.jsonl");
        AddLines(path, entries);
        return path;
    }

    private static void AddLines(string path, params PyDict[] entries)
    {
        File.AppendAllText(path, string.Concat(entries.Select(e => PyJson.Dumps(e) + "\n")));
    }

    private static PyDict UserLine(string text)
    {
        return new PyDict { ["type"] = "user", ["message"] = new PyDict { ["role"] = "user", ["content"] = text }, ["sessionId"] = "s" };
    }

    private static PyDict AiLine(string text)
    {
        return new PyDict { ["type"] = "ai-title", ["aiTitle"] = text, ["sessionId"] = "s" };
    }

    private static PyDict Prompt(string prompt, string session = "s", string? transcript = null, string? title = null)
    {
        var payload = new PyDict { ["prompt"] = prompt, ["session_id"] = session };
        if (transcript is not null)
        {
            payload["transcript_path"] = transcript;
        }
        if (title is not null)
        {
            payload["session_title"] = title;
        }
        return payload;
    }

    private void WriteReport(int pid, bool pie, double? at = null, int? reporter = null)
    {
        var path = h.Paths.EditorReportPath(pid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, PyJson.Dumps(new PyDict { ["pid"] = (long)(reporter ?? pid), ["pie"] = pie, ["at"] = at ?? h.Env.Clock }));
    }

    private void Registry(int pid, string json)
    {
        Directory.CreateDirectory(h.Paths.ClaudeSessionsDir);
        File.WriteAllText(Path.Combine(h.Paths.ClaudeSessionsDir, pid + ".json"), json);
    }

    [Fact]
    public void LiveTasksComeAheadOfLeftOverOnes()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "s100", title: "Live one"));
        h.Cli(100, "task", "start", "an older live task");
        h.Advance(5);
        h.RunHook(200, "UserPromptSubmit", Prompt("y", "s200", title: "Gone one"));
        for (var n = 0; n < Orchestrator.FEED_TASKS + 5; n++)
        {
            h.Advance(1);
            h.Cli(200, "task", "start", "dead " + n);
            using var db = h.Orch.connect();
            h.Cli(200, "task", "block", PyStr.Head(db.QueryOne("SELECT id FROM tasks WHERE title=?", "dead " + n)!.Str("id"), 8), "--on", "user", "--why", "w");
        }
        h.Env.Kill(200);
        var feed = Feed();

        var live = Task(feed, "an older live task")!;
        Assert.Equal("an older live task", Items(feed["tasks"])[0]["title"]);
        Assert.Equal(true, live["ownerAlive"]);
        Assert.Equal("Live one", live["ownerName"]);
        var left = Items(feed["tasks"]).Where(t => !(bool)t["ownerAlive"]!).ToList();
        Assert.Equal(Orchestrator.FEED_LEFTOVER_TASKS, left.Count);
        Assert.Equal("Gone one", left[0]["ownerName"]);
        Assert.Equal((long)Orchestrator.FEED_TASKS + 5, feed["tasksLeftOver"]);
        Assert.Equal("dead " + (Orchestrator.FEED_TASKS + 4), left[0]["title"]);
    }

    [Fact]
    public void LiveTasksHaveTheirOwnCap()
    {
        for (var n = 0; n < Orchestrator.FEED_TASKS + 3; n++)
        {
            h.Cli(100, "task", "start", "live " + n);
        }
        var feed = Feed();
        Assert.Equal(Orchestrator.FEED_TASKS, Items(feed["tasks"]).Count);
        Assert.Equal(0L, feed["tasksLeftOver"]);
    }

    [Fact]
    public void AnAgentOwnerIsAliveWhileItTalks()
    {
        h.Cli(null, "--as", "quiet", "task", "start", "quiet agent");
        Assert.Equal(true, Task(Feed(), "quiet agent")!["ownerAlive"]);
        h.Advance(Orchestrator.CLI_SILENCE + 1);
        Assert.Equal(false, Task(Feed(), "quiet agent")!["ownerAlive"]);
        h.Cli(null, "--as", "quiet", "heartbeat");
        Assert.Equal(true, Task(Feed(), "quiet agent")!["ownerAlive"]);
    }

    [Fact]
    public void ATaskBeingRelaunchedIsNotLeftOver()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "s100"));
        h.Cli(100, "task", "start", "relaunching");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE tasks SET state='resuming', resumed_at=?", h.Env.Clock));
        }
        h.Env.Kill(100);
        Assert.Equal(true, Task(Feed(), "relaunching")!["ownerAlive"]);
    }

    [Fact]
    public void AResumedSessionKeepsItsOldTasksLive()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "same", title: "Old name"));
        h.Cli(100, "task", "start", "waiting on the user");
        using (var db = h.Orch.connect())
        {
            h.Cli(100, "task", "block", PyStr.Head(db.QueryOne("SELECT id FROM tasks")!.Str("id"), 8), "--on", "user", "--why", "w");
        }
        h.Env.Kill(100);
        Assert.Equal(false, Task(Feed(), "waiting on the user")!["ownerAlive"]);
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", Prompt("continue", "same", title: "New name"));
        var task = Task(Feed(), "waiting on the user")!;
        Assert.Equal(true, task["ownerAlive"]);
        Assert.Equal(OrchHarness.Owner(100), task["owner"]);
        Assert.Equal("New name", task["ownerName"]);
    }

    [Fact]
    public void TitlesFollowOneRule()
    {
        var path = TranscriptFile(UserLine("first thing i asked"));
        var seen = new Dictionary<string, Orchestrator.TranscriptTitles>();
        h.RunHook(100, "SessionStart", new PyDict { ["session_id"] = "s", ["transcript_path"] = path });
        Assert.Equal("first thing i asked", Title(100));
        AddLines(path, AiLine("Generated title"));
        Refresh(seen);
        Assert.Equal("Generated title", Title(100));
        AddLines(path, AiLine("Better generated title"));
        Refresh(seen);
        Assert.Equal("Better generated title", Title(100));
        var offset = seen[path].Offset;
        Refresh(seen);
        Assert.Equal(offset, seen[path].Offset);
        Assert.Equal("Better generated title", Title(100));
        AddLines(path, new PyDict { ["type"] = "custom-title", ["customTitle"] = "My name", ["sessionId"] = "s" });
        Refresh(seen);
        Assert.Equal("My name", Title(100));
        AddLines(path, AiLine("Late generated title"));
        Refresh(seen);
        Assert.Equal("My name", Title(100));
        AddLines(path, new PyDict { ["type"] = "agent-name", ["agentName"] = "Other name", ["sessionId"] = "s" });
        Refresh(seen);
        Assert.Equal("Other name", Title(100));
        File.AppendAllText(path, "{\"type\":\"custom-title\",\"customTitle\":\"half written");
        Refresh(seen);
        Assert.Equal("Other name", Title(100));
        File.AppendAllText(path, "\"}\n");
        Refresh(seen);
        Assert.Equal("half written", Title(100));
    }

    [Fact]
    public void ANameAnAgentGaveItselfYieldsOnlyToTheUsersRename()
    {
        var path = TranscriptFile(UserLine("p"), AiLine("Generated"));
        h.RunHook(100, "UserPromptSubmit", Prompt("p", transcript: path));
        h.Cli(100, "name", "Self named");
        Refresh();
        Assert.Equal("Self named", Title(100));
        AddLines(path, new PyDict { ["type"] = "custom-title", ["customTitle"] = "User named" });
        Refresh();
        Assert.Equal("User named", Title(100));
    }

    [Fact]
    public void TheDesktopTitleStaysOverAGeneratedOne()
    {
        var path = TranscriptFile(AiLine("Generated"));
        h.RunHook(100, "UserPromptSubmit", Prompt("p", transcript: path, title: "Desktop title"));
        Refresh();
        Assert.Equal("Desktop title", Title(100));
    }

    [Fact]
    public void APromptStandsInWithNoTranscript()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("no transcript yet", transcript: Path.Combine(h.Project, "nothing-here.jsonl")));
        Refresh();
        Assert.Equal("no transcript yet", Title(100));
    }

    [Fact]
    public void ClearInTheSameProcessFollowsTheNewTranscript()
    {
        var path = TranscriptFile(AiLine("Old session"));
        var seen = new Dictionary<string, Orchestrator.TranscriptTitles>();
        h.RunHook(100, "UserPromptSubmit", Prompt("first", "s1", path));
        Refresh(seen);
        var other = TranscriptFile(UserLine("after /clear"));
        h.RunHook(100, "UserPromptSubmit", Prompt("after /clear", "s2", other));
        Refresh(seen);
        Assert.Equal("after /clear", Title(100));
        File.WriteAllText(other, PyJson.Dumps(AiLine("Rewritten")) + "\n");
        Refresh(seen);
        Assert.Equal("Rewritten", Title(100));
    }

    [Fact]
    public void AResumedSessionIsNotCalledContinue()
    {
        var path = TranscriptFile(UserLine("make the login page"), AiLine("Login page"));
        h.RunHook(100, "UserPromptSubmit", Prompt("make the login page", transcript: path));
        h.Env.Kill(100);
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", Prompt("continue", transcript: path));
        Assert.Equal("Login page", Title(400));

        h.Reset();
        path = TranscriptFile(UserLine("make the login page"));
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", Prompt("continue", transcript: path));
        Assert.Equal("make the login page", Title(400));
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE owners SET title='continue' WHERE owner=?", OrchHarness.Owner(400)));
        }
        AddLines(path, AiLine("Login page"));
        Refresh();
        Assert.Equal("Login page", Title(400));
    }

    [Fact]
    public void ATitleIgnoresWhatAPersonDidNotType()
    {
        var longPrompt = string.Concat(Enumerable.Repeat("word ", 100));
        var path = TranscriptFile(
            new PyDict { ["type"] = "user", ["isMeta"] = true, ["message"] = new PyDict { ["content"] = "meta" } },
            new PyDict { ["type"] = "user", ["isSidechain"] = true, ["message"] = new PyDict { ["content"] = "a subagent" } },
            new PyDict { ["type"] = "user", ["toolUseResult"] = new PyDict(), ["message"] = new PyDict { ["content"] = "tool output" } },
            new PyDict { ["type"] = "user", ["origin"] = new PyDict { ["kind"] = "task-notification" }, ["message"] = new PyDict { ["content"] = "a notification" } },
            UserLine("<command-name>/clear</command-name>"),
            UserLine("  Caveat: the messages below"),
            UserLine("Another Claude session sent a message"),
            UserLine("This session is being continued from a previous conversation"),
            new PyDict { ["type"] = "user", ["message"] = new PyDict { ["content"] = new List<object?> { new PyDict { ["type"] = "tool_result", ["content"] = "x" }, new PyDict { ["type"] = "text", ["text"] = "beside a result" } } } },
            new PyDict { ["type"] = "user", ["message"] = new PyDict { ["content"] = new List<object?> { new PyDict { ["type"] = "image" }, new PyDict { ["type"] = "text", ["text"] = longPrompt } } } },
            UserLine("a later prompt"));
        var titles = Orchestrator.transcript_titles(path);
        Assert.StartsWith("word word", titles.Prompt);
        Assert.True(titles.Prompt.Length <= Orchestrator.TITLE_PROMPT_MAX);
        Assert.DoesNotContain("  ", titles.Prompt);

        path = TranscriptFile(new PyDict { ["type"] = "assistant", ["message"] = new PyDict { ["content"] = "the words \"ai-title\" and \"user\" in a reply" } }, AiLine(""), new PyDict { ["type"] = "ai-title", ["aiTitle"] = 5L });
        File.AppendAllText(path, "\"not an object\"\n");
        titles = Orchestrator.transcript_titles(path);
        Assert.Equal("", titles.Ai);
        Assert.Equal("", titles.Name);
        Assert.Equal("", titles.Prompt);

        File.AppendAllBytes(path, [.. "{not json\n"u8, 0xff, 0xfe, .. "\"ai-title\"\n"u8]);
        AddLines(path, AiLine("Still found"));
        Assert.Equal("Still found", Orchestrator.transcript_titles(path).Ai);
        Assert.Equal("", Orchestrator.transcript_titles("").Ai);
        Assert.Equal("", Orchestrator.transcript_titles(null).Ai);
    }

    [Fact]
    public void ASessionWithNoHooksGetsItsNameFromTheRegistry()
    {
        Registry(100, """{"pid": 100, "sessionId": "abc", "cwd": "C:\\Work\\someone", "name": "Menu Layout", "nameSource": "user"}""");
        h.Cli(100, "heartbeat");
        Refresh();
        using (var db = h.Orch.connect())
        {
            var o = Orchestrator.get_owner(db, OrchHarness.Owner(100))!;
            Assert.Equal("Menu Layout", o.Str("title"));
            Assert.Equal(PyPath.Join(PyPath.DirName(h.Paths.ClaudeSessionsDir), "projects", "C--Work-someone", "abc.jsonl"), o.Str("transcript"));
            Assert.Equal(@"C:\Work\someone", o.Str("cwd"));
        }

        h.Reset();
        Registry(100, """{"pid": 100, "sessionId": "abc", "cwd": "C:\\Work\\someone", "name": "user-8b", "nameSource": "derived"}""");
        h.Cli(100, "heartbeat");
        Refresh();
        Assert.Equal("", Title(100));
        var folder = PyPath.Join(PyPath.DirName(h.Paths.ClaudeSessionsDir), "projects", "C--Work-someone");
        Directory.CreateDirectory(folder);
        AddLines(Path.Combine(folder, "abc.jsonl"), UserLine("hi there"), AiLine("From its transcript"));
        Refresh();
        Assert.Equal("From its transcript", Title(100));

        h.Reset();
        Registry(100, """{"pid": 100, "sessionId": "abc", "cwd": "C:\\x", "name": "MASTER_AGENT", "nameSource": "user"}""");
        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "hello", ["session_id"] = "abc", ["transcript_path"] = "" });
        Refresh();
        var agent = Items(Feed()["agents"]).First(a => (string)a["owner"]! == OrchHarness.Owner(100));
        Assert.Equal(Orchestrator.MASTER_AGENT_NAME, agent["displayName"]);
        Assert.Equal("MASTER_AGENT", agent["title"]);

        foreach (var odd in new[] { """["not", "a", "dict"]""", """{"pid": 100, "name": 5, "nameSource": "user", "cwd": 7, "sessionId": 8}""" })
        {
            Registry(100, odd);
            Refresh();
        }
    }

    [Fact]
    public void DisplayNames()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("p", title: "Menu fix"));
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        h.Cli(200, "heartbeat");
        h.Cli(null, "--as", "astra-shader-cache", "heartbeat");
        h.Cli(null, "--as", "bom-writer", "heartbeat");
        h.Cli(null, "--as", "named", "name", "Given Name");
        var feed = Feed();
        var names = Items(feed["agents"]).ToDictionary(a => (string)a["owner"]!, a => (string)a["displayName"]!);
        Assert.Equal("Menu fix", names[OrchHarness.Owner(100)]);
        Assert.Equal("Claude 200", names[OrchHarness.Owner(200)]);
        Assert.Equal("Astra: shader-cache", names["agent:astra-shader-cache"]);
        Assert.Equal("bom-writer", names["agent:bom-writer"]);
        Assert.Equal("Given Name", names["agent:named"]);
        Assert.Equal("Menu fix", ((PyDict)feed["lane"]!)["displayName"]);
        Assert.Equal("Menu fix", Items(feed["grants"])[0]["displayName"]);
        Assert.Equal("", Items(feed["agents"]).First(a => (string)a["owner"]! == "agent:bom-writer")["title"]);
        Assert.Equal("orchtest:A", Orchestrator.display_name("orchtest:A", null));
        Assert.Equal(true, Items(feed["agents"]).First(a => (string)a["owner"]! == OrchHarness.Owner(100))["working"]);
        h.Cli(null, "hold", "on", "--source", "editor", "--by", "u");
        Assert.Equal(new List<object?> { "Menu fix" }, ((PyDict)Feed()["hold"]!)["pausedNames"]);
        h.Cli(null, "hold", "off");
    }

    private PyDict Lane()
    {
        return (PyDict)Feed()["lane"]!;
    }

    [Fact]
    public void BuildActivity()
    {
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "x", "--wait", "0");
        Assert.Equal("has the editor for a build", Lane()["activity"]);
        Assert.Equal("preparing", Lane()["phase"]);
        h.Env.Proc(150, 100, "dotnet.exe", null, TOOL);
        Assert.Equal("building", Lane()["activity"]);
        Assert.Equal("preparing", Lane()["phase"]);
        h.Env.Kill(150);
        h.Env.Proc(151, 1, "dotnet.exe", null, TOOL);
        Assert.Equal("building", Lane()["activity"]);
        var (_, text) = h.Cli(100, "status", "--history", "0");
        Assert.Contains("preparing", text);
        Assert.DoesNotContain("building", text);
    }

    [Fact]
    public void PieActivity()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal("has the editor for PIE", Lane()["activity"]);
        h.Env.Proc(150, 1, "dotnet.exe", null, TOOL);
        Assert.Equal("has the editor for PIE", Lane()["activity"]);
        h.Env.Kill(150);
        h.Env.Proc(700, 1, "unrealeditor.exe", null, EDITOR);
        WriteReport(700, true);
        Assert.Equal("in PIE", Lane()["activity"]);
        Assert.Equal("preparing", Lane()["phase"]);
        WriteReport(700, false);
        Assert.Equal("has the editor for PIE", Lane()["activity"]);
        h.Env.Proc(160, 100, "python.exe", null, REMOTE_PYTHON);
        Assert.Equal("using the editor", Lane()["activity"]);
        h.Env.Kill(160);
        h.Env.Proc(160, 200, "python.exe", null, REMOTE_PYTHON);
        Assert.Equal("has the editor for PIE", Lane()["activity"]);
        h.Env.Kill(160);
        h.RunHook(100, "PreToolUse", new PyDict { ["tool_name"] = "mcp__unreal-engine__list_toolsets", ["tool_input"] = new PyDict(), ["session_id"] = "s" });
        Assert.Equal("using the editor", Lane()["activity"]);
        h.Post(100, "mcp__unreal-engine__list_toolsets");

        h.Reset();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE grants SET pie_started=1"));
        }
        Assert.Equal("in PIE", Lane()["activity"]);
        h.Env.Proc(700, 1, "unrealeditor.exe", null, EDITOR);
        WriteReport(700, false);
        Assert.Equal("has the editor for PIE", Lane()["activity"]);
    }

    [Fact]
    public void OtherActivities()
    {
        h.Cli(100, "acquire", "--kind", "Editor", "--purpose", "x", "--wait", "0");
        Assert.Equal("using the editor", Lane()["activity"]);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Sync", "--purpose", "x", "--wait", "0");
        Assert.Equal("has the editor for a p4 sync", Lane()["activity"]);
        h.Env.Proc(150, 100, "p4.exe", null, "p4 sync //stream/...");
        Assert.Equal("syncing from p4", Lane()["activity"]);

        h.Reset();
        h.Bash(100, OrchHarness.BUILD);
        Assert.Equal("building", Lane()["activity"]);
        Assert.Equal(true, Lane()["implicit"]);
        h.Post(100);
        h.Bash(100, "python Tools/Orchestrator/tools/ue_python.py probe.py");
        Assert.Equal("using the editor", Lane()["activity"]);
        h.Post(100);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Test", "--purpose", "x", "--wait", "0");
        var feed = Feed();
        Assert.Null(feed["lane"]);
        Assert.Equal("has the editor for tests", Items(feed["grants"])[0]["activity"]);
        Assert.Equal(0L, Items(feed["grants"])[0]["editorPid"]);
        h.Env.Proc(150, 100, "unrealeditor.exe", null, EDITOR + " -game");
        Assert.Equal("testing", Items(Feed()["grants"])[0]["activity"]);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "x", "--wait", "0");
        Assert.Equal("deploying", Items(Feed()["grants"])[0]["activity"]);

        h.Reset();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal("queued", Items(Feed()["queue"])[0]["activity"]);
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE grants SET state='releasing' WHERE owner=?", OrchHarness.Owner(100)));
        h.Orch.write_status(db, h.Env.TakeSnapshot());
        Assert.Equal("finishing up", ((PyDict)h.StatusFeed()["lane"]!)["activity"]);
    }

    [Fact]
    public void EveryEditorIsListed()
    {
        Assert.Empty(Items(Feed()["editors"]));
        h.Env.Proc(40, 1, "unrealeditor.exe", null, EDITOR + " -nullrhi -unattended");
        h.Env.Proc(60, 1, "unrealeditor.exe", null, "UnrealEditor.exe \"C:/x/MyGame.uproject\" -slnodlssg");
        h.Env.Proc(70, 1, "unrealeditor.exe", null, "UnrealEditor.exe C:/x/Other.uproject");
        h.Env.Proc(80, 1, "unrealeditor-cmd.exe", null, "UnrealEditor-Cmd.exe C:/x/MyGame.uproject -run=Foo");
        h.Env.Proc(90, 1, "unrealeditor.exe", null, EDITOR + " -game");
        var rows = Items(Feed()["editors"]);
        Assert.Equal(new long[] { 60, 40 }, rows.Select(r => (long)r["pid"]!));
        Assert.Equal("main", rows[0]["role"]);
        Assert.Equal(true, rows[0]["rendering"]);
        Assert.Equal("headless", rows[1]["role"]);
        Assert.Equal(false, rows[1]["rendering"]);
        Assert.Equal(new[] { 60, 40 }, UnrealProcesses.EditorPids(h.Env.TakeSnapshot(), h.Paths.Info));
        h.Env.Proc(30, 1, "unrealeditor.exe", 100000, EDITOR);
        rows = Items(Feed()["editors"]);
        Assert.Equal(new (long, string)[] { (60, "main"), (30, "second"), (40, "headless") }, rows.Select(r => ((long)r["pid"]!, (string)r["role"]!)));
        h.Env.Kill(60);
        h.Env.Kill(30);
        Assert.Equal("headless", Items(Feed()["editors"]).Single()["role"]);
    }

    [Fact]
    public void TheLaneMeansTheMainEditor()
    {
        h.Env.Proc(60, 1, "unrealeditor.exe", null, EDITOR);
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal(60L, Lane()["editorPid"]);
        h.Env.Proc(61, 1, "unrealeditor.exe", null, EDITOR);
        h.Cli(100, "begin", "--id", h.Active()[0].Str("id"), "--editor-pid", "61");
        Assert.Equal(61L, Lane()["editorPid"]);
        h.Env.Kill(61);
        Assert.Equal(60L, Lane()["editorPid"]);
    }

    private void Probe(string json)
    {
        using var db = h.Orch.connect();
        db.Tx(() => db.MetaSet("pie_probe", json));
    }

    private object? Pie(int index = 0)
    {
        return Items(Feed()["editors"])[index]["pie"];
    }

    [Fact]
    public void PieStateIsNeverAGuess()
    {
        h.Env.Proc(60, 1, "unrealeditor.exe", null, EDITOR);
        h.Env.Proc(40, 1, "unrealeditor.exe", null, EDITOR + " -nullrhi");
        Assert.Null(Pie());
        Assert.Null(Pie(1));
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = true, ["editor_pid"] = 60L, ["reachable"] = true }));
        Assert.Equal(true, Pie());
        Assert.Null(Pie(1));
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = false, ["editor_pid"] = 60L }));
        Assert.Equal(false, Pie());
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = false, ["editor_pid"] = 60L, ["reachable"] = false }));
        Assert.Null(Pie());
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock - Orchestrator.PIE_PROBE_TTL * 3 - 1, ["running"] = true, ["editor_pid"] = 60L }));
        Assert.Null(Pie());
        WriteReport(60, true);
        Assert.Equal(true, Pie());
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = false, ["editor_pid"] = 60L }));
        Assert.Equal(true, Pie());
        WriteReport(60, false);
        Probe(PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = true, ["editor_pid"] = 60L }));
        Assert.Equal(false, Pie());
        Probe("{}");
        WriteReport(60, true, h.Env.Clock - Orchestrator.EDITOR_REPORT_TTL - 1);
        Assert.Null(Pie());
        WriteReport(60, true, reporter: 61);
        Assert.Null(Pie());
        foreach (var odd in new[] { "{not json", "[1]", """{"pid": 60, "pie": 1, "at": 1900000000}""", """{"pid": 60, "pie": true}""", """{"pid": 60, "pie": true, "at": "soon"}""" })
        {
            File.WriteAllText(h.Paths.EditorReportPath(60), odd);
            Assert.Null(Pie());
        }
    }

    private PyDict Row(long pid)
    {
        return Items(Feed()["editors"]).First(r => (long)r["pid"]! == pid);
    }

    [Fact]
    public void TheFeedSaysWhoIsOnEachEditor()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("p", title: "Menu fix"));
        h.Env.Proc(60, 1, "unrealeditor.exe", null, EDITOR);
        Assert.Equal("", Row(60)["onIt"]);
        Assert.Equal("", Row(60)["onItName"]);
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal(OrchHarness.Owner(100), Row(60)["onIt"]);
        Assert.Equal("Menu fix", Row(60)["onItName"]);
        h.Env.Proc(140, 100, "unrealeditor.exe", null, EDITOR + " -nullrhi");
        Assert.Equal(OrchHarness.Owner(100), Row(140)["onIt"]);
        h.Cli(null, "hold", "on", "--source", "editor", "--by", "u");
        Assert.Equal("user", Row(60)["onIt"]);
        Assert.Equal("you", Row(60)["onItName"]);
        h.Cli(null, "hold", "off");

        h.Reset();
        h.Env.Proc(40, 1, "unrealeditor.exe", (long)((h.Env.Clock - 600) * 1e7) + Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH, EDITOR + " -nullrhi");
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        Assert.Equal("", Row(40)["onIt"]);
        h.Env.Proc(41, 1, "unrealeditor.exe", (long)(h.Env.Clock * 1e7) + Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH, EDITOR + " -nullrhi");
        Assert.Equal(OrchHarness.Owner(100), Row(41)["onIt"]);
    }

    private PyDict Watch(params int[] hung)
    {
        h.Env.HungWindows.Clear();
        h.Env.HungWindows.UnionWith(hung);
        using var db = h.Orch.connect();
        h.Orch.refresh_editor_watch(db, h.Env.TakeSnapshot(), h.Env.Clock);
        return Items(Feed()["editors"])[0];
    }

    [Fact]
    public void AFrozenEditorShowsInTheFeed()
    {
        h.Env.Proc(60, 1, "unrealeditor.exe", null, EDITOR);
        var row = Watch();
        Assert.Equal(0L, row["notRespondingSince"]);
        Assert.Equal(false, row["frozen"]);
        row = Watch(60, 999);
        var since = h.Env.Clock;
        Assert.Equal(since, row["notRespondingSince"]);
        Assert.Equal(false, row["frozen"]);
        h.Advance(Orchestrator.FROZEN_EDITOR_SECONDS - 1);
        row = Watch(60);
        Assert.Equal(since, row["notRespondingSince"]);
        Assert.Equal(false, row["frozen"]);
        h.Advance(2);
        Assert.Equal(true, Watch(60)["frozen"]);
        Assert.Equal("red", ((PyDict)h.StatusFeed()["summary"]!)["dot"]);
        row = Watch();
        Assert.Equal(0L, row["notRespondingSince"]);
        Assert.Equal(false, row["frozen"]);
        Watch(60);
        h.Env.Kill(60);
        using var db = h.Orch.connect();
        h.Orch.refresh_editor_watch(db, h.Env.TakeSnapshot(), h.Env.Clock);
        Assert.Equal("{}", db.MetaGet(Orchestrator.EDITOR_HUNG_KEY));
    }

    [Fact]
    public void TheRealWindowCheckRuns()
    {
        Assert.NotNull(new OrchEnvironment().HungWindowPids());
    }

    [Fact]
    public void TurnClock()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        var lane = Lane();
        Assert.Equal(0L, lane["turnDueAt"]);
        Assert.Equal(0L, lane["turnBackAt"]);
        var acquired = (double)lane["acquiredAt"]!;
        h.Advance(60);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        lane = Lane();
        Assert.Equal(acquired + Orchestrator.LANE_TURN, lane["turnDueAt"]);
        Assert.Equal((double)lane["turnDueAt"]! + Orchestrator.LANE_TURN_HARD_STOP, lane["turnBackAt"]);
        Assert.Equal(0L, Items(Feed()["queue"])[0]["turnDueAt"]);
        h.Advance(Orchestrator.LANE_TURN - 200);
        h.Cli(300, "heartbeat");
        lane = Lane();
        Assert.Equal(acquired + Orchestrator.LANE_TURN, lane["turnDueAt"]);
        using (var db = h.Orch.connect())
        {
            var holder = Orchestrator.lane_holder(db)!;
            Assert.Equal(5, Orchestrator.lane_turn_overrun(db, holder, (double)lane["turnDueAt"]! + 5));
            Assert.Equal(0, Orchestrator.lane_turn_overrun(db, holder, (double)lane["turnDueAt"]! - 5));
        }

        h.Reset();
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        h.Advance(Orchestrator.LANE_TURN + 300);
        var queuedAt = h.Env.Clock;
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal(queuedAt + Orchestrator.LANE_TURN_NOTICE, Lane()["turnDueAt"]);
        h.Cli(null, "hold", "on", "--source", "editor", "--by", "u");
        Assert.Equal(0L, Lane()["turnDueAt"]);
        h.Cli(null, "hold", "off");

        h.Reset();
        h.Bash(100, OrchHarness.BUILD);
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal(0L, Lane()["turnDueAt"]);
    }

    private const int AGE_OUT = Orchestrator.AGE_OUT_SECONDS;

    private PyDict? AgentRow(string name)
    {
        return Items(Feed()["agents"]).FirstOrDefault(a => (string)a["owner"]! == name);
    }

    private int JournalLines(string kind)
    {
        return File.ReadAllLines(h.Paths.EventsPath).Count(line => line.Contains(" " + kind + " ", StringComparison.Ordinal));
    }

    [Fact]
    public void ASilentOwnerWithNoProcessLeavesTheFeedAndCanComeBack()
    {
        const string NAME = "agent:bom-live";
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "s100"));
        h.Cli(null, "--as", "bom-live", "inbox", "some-work");
        Assert.NotNull(AgentRow(NAME));
        h.Advance(AGE_OUT - 10);
        Note(100, "s100");
        Assert.Equal("silent", AgentRow(NAME)!["state"]);
        h.Advance(20);
        Note(100, "s100");
        Assert.Null(AgentRow(NAME));
        using (var db = h.Orch.connect())
        {
            Assert.NotEqual(0, Orchestrator.get_owner(db, NAME)!.Real("dead_at"));
            Assert.Contains(NAME, db.MetaGet(Orchestrator.CHANNEL_MEMBERS_KEY + "some-work")!);
        }
        Assert.Equal(1, JournalLines("gone"));
        Assert.Contains(NAME, File.ReadAllLines(h.Paths.EventsPath).Single(line => line.Contains(" gone ", StringComparison.Ordinal)));
        Feed();
        Assert.Equal(1, JournalLines("gone"));
        var (code, text) = h.Cli(100, "msg", "--to", "some-work", "are you there");
        Assert.Equal(0, code);
        Assert.Contains(NAME, text);
        (code, text) = h.Cli(100, "msg", "--to", NAME, "direct too");
        Assert.Equal(0, code);
        Assert.Contains(NAME, text);
        (code, text) = h.Cli(null, "--as", "bom-live", "inbox");
        Assert.Contains("are you there", text);
        Assert.Contains("direct too", text);
        Assert.Equal(true, AgentRow(NAME)!["working"]);
        using (var db = h.Orch.connect())
        {
            Assert.Equal(0, Orchestrator.get_owner(db, NAME)!.Real("dead_at"));
        }
        Assert.Equal(1, JournalLines("back"));
        Assert.NotNull(AgentRow(NAME));
        Assert.Equal(1, JournalLines("gone"));
    }

    [Fact]
    public void ItsTaskExpiresWithItAndAnyOwnerWithNoProcessAgesOut()
    {
        h.Cli(null, "--as", "gone-with-task", "task", "start", "its task");
        h.Advance(AGE_OUT + 1);
        Feed();
        Assert.Equal("expired", Row("its task").Str("state"));

        h.Reset();
        h.Cli(null, "--owner", "codex:no-pid", "heartbeat");
        h.Advance(AGE_OUT + 1);
        Assert.Null(AgentRow("codex:no-pid"));
    }

    [Fact]
    public void AnOwnerWithAProcessIsNotAgedOut()
    {
        h.Cli(100, "heartbeat");
        h.Advance(AGE_OUT * 3.0);
        Assert.Equal("silent", AgentRow(OrchHarness.Owner(100))!["state"]);
        using (var db = h.Orch.connect())
        {
            Assert.Equal(0, Orchestrator.get_owner(db, OrchHarness.Owner(100))!.Real("dead_at"));
        }
        h.Env.Kill(100);
        Feed();
        using (var db = h.Orch.connect())
        {
            var deadAt = Orchestrator.get_owner(db, OrchHarness.Owner(100))!.Real("dead_at");
            Assert.NotEqual(0, deadAt);
            h.Env.Proc(100, 1, "claude.exe", 999);
            db.Tx(() => h.Orch.ensure_owner(db, OrchHarness.Owner(100), "claude", 100, 1000));
            Assert.Equal(deadAt, Orchestrator.get_owner(db, OrchHarness.Owner(100))!.Real("dead_at"));
        }
    }

    [Fact]
    public void TheFeedSaysWhatAStateMeans()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "s100"));
        h.RunHook(100, "PreToolUse", new PyDict { ["tool_name"] = "Read", ["tool_input"] = new PyDict(), ["session_id"] = "s100" });
        Assert.Equal("running a tool", AgentRow(OrchHarness.Owner(100))!["stateText"]);
        h.Post(100, "Read");
        h.Env.Proc(150, 100, "bash.exe");
        h.RunHook(100, "Stop", new PyDict { ["session_id"] = "s100" });
        var row = AgentRow(OrchHarness.Owner(100))!;
        Assert.Equal("background", row["state"]);
        Assert.Equal("running something in the background", row["stateText"]);
        Assert.Superset(new HashSet<string>([.. Orchestrator.WORKING_STATES, "waiting-user", "idle", "silent", "hung", "stale-background"]),
            Orchestrator.AGENT_STATE_WORDS.Keys.ToHashSet());
    }

    [Fact]
    public void ATaskWaitingOnTheUsersTest()
    {
        var (_, text) = h.Cli(300, "task", "start", "Menu layout", "--next", "install");
        var tid = text.Split(' ')[1];
        var (code, accepted) = h.Cli(300, "task", "test", tid, "--why", "open the menu in PIE and check the layout");
        Assert.Equal(0, code);
        Assert.Contains("test", accepted);
        var row = Row("Menu layout");
        Assert.Equal(("blocked", "user-test"), (row.Str("state"), row.Str("blocked_on")));
        Assert.Equal("open the menu in PIE and check the layout", row.Str("why"));
        Assert.Equal("user-test", Task(Feed(), "Menu layout")!["blockedOn"]);
        Assert.Null(h.RunHook(300, "Stop", new PyDict()));

        h.Env.Kill(300);
        h.Tick();
        Assert.Equal("blocked", Row("Menu layout").Str("state"));

        h.Cli(200, "task", "start", "Still going");
        var reason = (string)h.RunHook(200, "Stop", new PyDict())!["reason"]!;
        Assert.Contains("task test", reason);
        Assert.Contains("--on agent:", reason);
        Assert.Contains("--on background", reason);
    }

    private DbRow Row(string title)
    {
        using var db = h.Orch.connect();
        return db.QueryOne("SELECT * FROM tasks WHERE title=?", title)!;
    }

    private string Id8(string title)
    {
        return PyStr.Head(Row(title).Str("id"), 8);
    }

    private int ExpireLines()
    {
        return File.ReadAllLines(h.Paths.EventsPath).Count(line => line.Contains(" expire ", StringComparison.Ordinal));
    }

    private void Note(int pid, string session)
    {
        h.RunHook(pid, "Notification", new PyDict { ["message"] = "keep alive", ["session_id"] = session });
    }

    [Fact]
    public void OldTasksWithNoLiveOwnerExpire()
    {
        h.RunHook(200, "UserPromptSubmit", Prompt("y", "s200", title: "Gone one"));
        h.Cli(200, "task", "start", "with notes", "--next", "keep this", "--files", "A.cpp");
        h.Cli(200, "task", "block", Id8("with notes"), "--on", "user", "--why", "which map?");
        h.Cli(200, "task", "start", "running when it died");
        h.Cli(200, "task", "start", "finished");
        h.Cli(200, "task", "done", Id8("finished"), "--evidence", "e");
        h.Cli(200, "task", "start", "dropped");
        h.Cli(200, "task", "cancel", Id8("dropped"), "--why", "w");
        h.Env.Kill(200);
        Assert.Equal(2L, Feed()["tasksLeftOver"]);
        var updated = Row("with notes").Real("updated");
        h.Advance(AGE_OUT - 10);
        var feed = Feed();
        Assert.Equal("blocked", Row("with notes").Str("state"));
        Assert.Equal(2L, feed["tasksLeftOver"]);
        h.Advance(20);
        feed = Feed();
        var row = Row("with notes");
        Assert.Equal("expired", row.Str("state"));
        Assert.Equal("expired", Row("running when it died").Str("state"));
        Assert.Equal("keep this", row.Str("next_step"));
        Assert.Equal("A.cpp", row.Str("files"));
        Assert.Equal("user", row.Str("blocked_on"));
        Assert.Equal("which map?", row.Str("why"));
        Assert.Equal(updated, row.Real("updated"));
        Assert.Equal(0L, feed["tasksLeftOver"]);
        Assert.Empty(Items(feed["tasks"]));
        Assert.DoesNotContain("with notes", h.Cli(100, "status", "--history", "0").Out);
        Assert.DoesNotContain("with notes", h.Cli(100, "task", "list").Out);
        Assert.Contains("expired", h.Cli(100, "task", "list", "--all").Out);
        Assert.Equal("done", Row("finished").Str("state"));
        Assert.Equal("cancelled", Row("dropped").Str("state"));
        Assert.Equal(2, ExpireLines());
        Assert.Contains(File.ReadAllLines(h.Paths.EventsPath), line => line.Contains(" expire ", StringComparison.Ordinal) && line.Contains("was blocked: no live owner", StringComparison.Ordinal));
        h.Advance(600);
        Feed();
        Assert.Equal(2, ExpireLines());
    }

    [Fact]
    public void OtherOwnersWithNothingAliveExpireToo()
    {
        h.Cli(null, "--as", "quiet", "task", "start", "quiet agent");
        h.Advance(AGE_OUT + 1);
        Feed();
        Assert.Equal("expired", Row("quiet agent").Str("state"));

        h.Reset();
        h.Cli(200, "task", "start", "parked one");
        using (var db = h.Orch.connect())
        {
            db.Tx(() => db.Execute("UPDATE tasks SET state='parked'"));
        }
        h.RunHook(200, "SessionEnd", new PyDict { ["reason"] = "clear", ["session_id"] = "s200" });
        h.Advance(AGE_OUT + 1);
        Feed();
        Assert.Equal("expired", Row("parked one").Str("state"));
    }

    [Fact]
    public void ALiveOwnerKeepsItsTask()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "s100"));
        h.Cli(100, "task", "start", "waiting a long time");
        h.Cli(100, "task", "block", Id8("waiting a long time"), "--on", "user", "--why", "w");
        for (var i = 0; i < 3; i++)
        {
            h.Advance(AGE_OUT);
            Note(100, "s100");
            Feed();
        }
        Assert.Equal("blocked", Row("waiting a long time").Str("state"));

        h.Reset();
        h.RunHook(100, "UserPromptSubmit", Prompt("x", "same"));
        h.Cli(100, "task", "start", "on a resumed session");
        h.Cli(100, "task", "block", Id8("on a resumed session"), "--on", "user", "--why", "w");
        h.Env.Kill(100);
        Feed();
        h.Advance(AGE_OUT + 1);
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", Prompt("continue", "same"));
        Feed();
        Assert.Equal("blocked", Row("on a resumed session").Str("state"));
    }

    [Fact]
    public void AClaimKeepsOrBringsBackATask()
    {
        h.Cli(200, "task", "start", "claimed in time");
        h.Env.Kill(200);
        Feed();
        h.Advance(AGE_OUT - 10);
        h.Cli(100, "task", "claim", Id8("claimed in time"));
        h.Advance(20);
        Feed();
        Assert.Equal("in_progress", Row("claimed in time").Str("state"));
        Assert.Equal(OrchHarness.Owner(100), Row("claimed in time").Str("owner"));

        h.Reset();
        h.Cli(200, "task", "start", "claimed late");
        h.Env.Kill(200);
        Feed();
        h.Advance(AGE_OUT + 1);
        Feed();
        Assert.Equal("expired", Row("claimed late").Str("state"));
        Assert.Equal(0, h.Cli(100, "task", "claim", Id8("claimed late")).Code);
        Assert.Equal("in_progress", Row("claimed late").Str("state"));
        Assert.Equal(OrchHarness.Owner(100), Row("claimed late").Str("owner"));
        Assert.Equal(h.Env.Clock, Row("claimed late").Real("updated"));
        Assert.Equal(true, Task(Feed(), "claimed late")!["ownerAlive"]);
        h.Advance(AGE_OUT + 1);
        Note(100, "s100");
        Feed();
        Assert.Equal("in_progress", Row("claimed late").Str("state"));
        h.Env.Kill(100);
        Feed();
        h.Advance(AGE_OUT + 1);
        Feed();
        Assert.Equal("expired", Row("claimed late").Str("state"));
    }

    [Fact]
    public void ExpiredTasksStayOutOfTheRelaunch()
    {
        h.Env.Claude = "claude.exe";
        h.RunHook(200, "UserPromptSubmit", Prompt("y", "s200"));
        h.Cli(200, "task", "start", "would be relaunched");
        h.Env.Kill(200);
        Feed();
        Assert.Equal("orphaned", Row("would be relaunched").Str("state"));
        h.Advance(AGE_OUT + 1);
        Feed();
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE tasks SET updated=?", h.Env.Clock));
        h.Orch.resurrect(db, h.Env.TakeSnapshot());
        Assert.Empty(h.Env.Launches);
        Assert.Equal("expired", Row("would be relaunched").Str("state"));
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", Prompt("continue", "s200"));
        Assert.Equal("expired", Row("would be relaunched").Str("state"));
        var brief = h.RunHook(400, "SessionStart", new PyDict { ["session_id"] = "s200" });
        Assert.DoesNotContain("would be relaunched", OrchHarness.Dump(brief));
    }

    [Fact]
    public void ATaskBeingRelaunchedDoesNotExpire()
    {
        h.RunHook(200, "UserPromptSubmit", Prompt("y", "s200"));
        h.Cli(200, "task", "start", "being relaunched");
        h.Env.Kill(200);
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE tasks SET state='resuming', resumed_at=?", h.Env.Clock));
        h.Orch.expire_old_tasks(db, [], h.Env.Clock + AGE_OUT + 1);
        Assert.Equal("resuming", Row("being relaunched").Str("state"));
    }

    private PyDict Summary()
    {
        return (PyDict)Feed()["summary"]!;
    }

    [Fact]
    public void TheSummaryDecidesTheChip()
    {
        h.RunHook(100, "UserPromptSubmit", Prompt("p", title: "Menu fix"));
        var result = Summary();
        Assert.Equal("free", result["state"]);
        Assert.Equal("green", result["dot"]);
        Assert.Equal("Editor free - 1 agent working", result["text"]);
        Assert.Empty((List<object?>)result["takePauses"]!);
        h.Cli(100, "acquire", "--kind", "Build", "--purpose", "x", "--wait", "0");
        result = Summary();
        Assert.Equal("lane", result["state"]);
        Assert.Equal("orange", result["dot"]);
        Assert.Equal("Menu fix - has the editor for a build", result["text"]);
        Assert.Equal(new List<object?> { "Menu fix" }, result["takePauses"]);
        h.RunHook(200, "UserPromptSubmit", Prompt("q", "s2", title: "Other"));
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        Assert.Equal(new List<object?> { "Menu fix", "Other" }, Summary()["takePauses"]);
        h.Cli(100, "finish", "--evidence", "x");
        h.Cli(200, "cancel");
        result = Summary();
        Assert.Equal("free", result["state"]);
        Assert.Equal("Editor free - 2 agents working", result["text"]);
        h.Cli(200, "acquire", "--kind", "Deploy", "--purpose", "d", "--wait", "0");
        h.Cli(100, "acquire", "--kind", "Deploy", "--purpose", "e", "--wait", "0");
        result = Summary();
        Assert.Equal("free", result["state"]);
        Assert.Empty((List<object?>)result["takePauses"]!);
    }

    [Fact]
    public void AQueueWithNoHolderIsOrange()
    {
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        h.Cli(200, "acquire", "--kind", "PIE", "--purpose", "y", "--wait", "0");
        h.Cli(100, "finish", "--evidence", "x");
        using var db = h.Orch.connect();
        db.Tx(() => db.Execute("UPDATE grants SET state='queued' WHERE owner=?", OrchHarness.Owner(200)));
        h.Orch.write_status(db, h.Env.TakeSnapshot());
        var result = (PyDict)h.StatusFeed()["summary"]!;
        Assert.Equal("waiting", result["state"]);
        Assert.Equal("orange", result["dot"]);
        Assert.Equal("1 agent waiting for the editor", result["text"]);
    }

    [Fact]
    public void AnOccupantWithNobodyQueuedStaysGreen()
    {
        h.Env.Proc(60, 1, "unrealeditor.exe", null, EDITOR);
        WriteReport(60, true);
        var result = Summary();
        Assert.Equal("pie", result["state"]);
        Assert.Equal("green", result["dot"]);
        Assert.Equal("Your PIE - no agent waiting", result["text"]);
        Assert.Equal(60L, result["piePid"]);
        WriteReport(60, false);
        h.Env.Proc(800, 1, "dotnet.exe", Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH + (long)((h.Env.Clock - 30) * 1e7), TOOL);
        result = Summary();
        Assert.Equal("occupied", result["state"]);
        Assert.Equal("green", result["dot"]);
        Assert.Equal(0L, result["piePid"]);
        h.Env.Kill(800);
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "x", "--wait", "0");
        h.Cli(null, "hold", "on", "--source", "editor", "--by", "u");
        result = Summary();
        Assert.Equal("hold", result["state"]);
        Assert.Equal("blue", result["dot"]);
        Assert.Empty((List<object?>)result["takePauses"]!);
        h.Cli(null, "hold", "off");
    }
}
