using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py test_classification and test_read_only_editor_queries: how a tool call is classified.</summary>
public sealed class ClassificationTests
{
    private const string BUILD = OrchHarness.BUILD;

    private static readonly OrchProject PROJECT = new(@"C:\x", @"C:\x\MyGame.uproject");

    public static TheoryData<string, string?> Cases => new()
    {
        { "grep -n \"Build.bat\" CLAUDE.md", null },
        { BUILD, "build" },
        { BUILD + " -singlefile=\"C:/x/A.cpp\"", "free" },
        { "ls Binaries | grep UnrealEditor-MyGame", null },
        { "Start-Process \"C:\\UE\\UnrealEditor.exe\" -ArgumentList '\"C:\\x\\MyGame.uproject\"'", "editor" },
        { "& \"C:\\UE\\UnrealEditor.exe\" \"C:\\x\\MyGame.uproject\" -server -game -log -nosteam -NoLiveCoding", "test" },
        { "Get-CimInstance Win32_Process | Where-Object { $_.Name -match 'Unreal|Coding' }", null },
        { "python Tools/Orchestrator/tools/ue_python.py probe.py", "editor" },
        { "p4 edit Source/MyGame/A.cpp", "p4" },
        { "p4 -c ws sync //stream/...", "sync" },
        { "p4 revert -k Source/A.cpp", "p4" },
        { "p4 opened", null },
        { "p4 status Source/...", null },
        { "cat > f.py <<'EOF'\nsubprocess.run(['Build.bat'])\nEOF\npython f.py", null },
        { "python - <<'EOF'\nsubprocess.run(['UnrealEditor.exe', 'x'])\nEOF", "editor" },
        { "echo \"run Build.bat later\"", null },
        { "if (Test-Path x) { & \"C:\\UE\\Build.bat\" MyGameEditor Win64 Development }", "build" },
        { "$p = Get-Process UnrealEditor -ErrorAction SilentlyContinue; if ($p) { \"open\" }", null },
        { "taskkill /F /IM UnrealEditor.exe", "editor" },
        { "tools/deploy.cmd --upload", "deploy" },
        { "steamcmd +login builder +run_app_build app_build.vdf +quit", "deploy" },
        { "powershell -NoProfile -File tools/report.ps1 -Action Status", null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Classify(string command, string? want)
    {
        Assert.Equal(want, Classifier.ClassifyCommand(command, null, PROJECT).Category);
    }

    private static readonly Lazy<(string Reader, string Writer)> SCRIPTS = new(() =>
    {
        var folder = Directory.CreateTempSubdirectory("orch_ro_").FullName;
        var reader = Path.Combine(folder, "peek.py").Replace('\\', '/');
        var writer = Path.Combine(folder, "poke.py").Replace('\\', '/');
        File.WriteAllText(reader, "\"\"\"Prints the audio state. ORCH: read-only\"\"\"\nimport unreal\n");
        File.WriteAllText(writer, "import unreal\nunreal.EditorLevelLibrary.spawn_actor_from_class(None, None)\n");
        return (reader, writer);
    });

    [Theory]
    [InlineData(0, "inspect")]
    [InlineData(1, "inspect")]
    [InlineData(2, "editor")]
    [InlineData(3, "editor")]
    [InlineData(4, "editor")]
    [InlineData(5, "editor")]
    public void ReadOnlyEditorQueries(int index, string want)
    {
        var (reader, writer) = SCRIPTS.Value;
        var commands = new[]
        {
            "python Tools/Orchestrator/tools/ue_python.py " + reader,
            "timeout 30 python Tools/Orchestrator/tools/ue_python.py \"" + reader + "\" --set mode=read 2>&1 | tail -3",
            "python Tools/Orchestrator/tools/ue_python.py " + writer,
            "python Tools/Orchestrator/tools/ue_python.py $SP/peek.py",
            "python Tools/Orchestrator/tools/ue_python.py " + reader + " --set x=editor_request_begin_play",
            "python Tools/Orchestrator/tools/ue_python.py " + reader + "; python Tools/Orchestrator/tools/ue_python.py " + writer,
        };
        Assert.Equal(want, Classifier.ClassifyCommand(commands[index], null, new OrchProject(Path.GetTempPath(), "")).Category);
    }

    [Fact]
    public void FlagsAndUnrealTools()
    {
        var sync = Classifier.ClassifyCommand("p4 -c ws revert Source/A.cpp \"x y\"", null, PROJECT);
        Assert.Equal("{\"p4verb\": \"revert\", \"p4args\": [\"Source/A.cpp\", \"\\\"x y\\\"\"]}", PyJson.Dumps(sync.Flags));
        var live = Classifier.ClassifyCommand("UnrealEditor-Cmd.exe x -run=foo; LiveCoding.exe", null, PROJECT);
        Assert.Equal("build", live.Category);
        Assert.True(live.Flag("livecoding"));
        var mcp = Classifier.ClassifyTool("mcp__unreal-engine__call_tool", new PyDict { ["tool"] = "editor_request_begin_play" }, null, PROJECT);
        Assert.Equal("editor", mcp.Category);
        Assert.True(mcp.Flag("pie_start"));
        Assert.Equal("inspect", Classifier.ClassifyTool("mcp__unreal-engine__list_toolsets", new PyDict(), null, PROJECT).Category);
        Assert.Equal("inspect", Classifier.ClassifyTool("mcp__unreal-mcp__call_tool", new PyDict { ["q"] = "IsPIERunning" }, null, PROJECT).Category);
        Assert.Null(Classifier.ClassifyTool("Read", new PyDict { ["file_path"] = "Build.bat" }, null, PROJECT).Category);
    }

    [Fact]
    public void KillOfAnUnrealPidIsAnEditorCommand()
    {
        var snap = new Snapshot([new Proc(4242, 1, "UnrealEditor.exe", 1, "UnrealEditor.exe MyGame.uproject")]);
        Assert.Equal("editor", Classifier.ClassifyCommand("Stop-Process -Id 4242 -Force", snap, PROJECT).Category);
        Assert.Null(Classifier.ClassifyCommand("Stop-Process -Id 4243 -Force", snap, PROJECT).Category);
    }

    [Fact]
    public void DebugClassifyLineFormat()
    {
        Assert.Equal("{\"category\": \"sync\", \"kind\": \"Sync\", \"flags\": {\"p4args\": [\"//stream/...\"], \"p4verb\": \"sync\"}}",
            DebugClassify.ClassifyLine("{\"tool\": \"Bash\", \"input\": {\"command\": \"p4 sync //stream/...\"}}", PROJECT));
        Assert.Equal("{\"category\": null, \"kind\": null, \"flags\": {}}", DebugClassify.ClassifyLine("{\"tool\": \"Read\", \"input\": {}}", PROJECT));
    }
}
