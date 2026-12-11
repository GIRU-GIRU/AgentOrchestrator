using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// What orch.py derives from the project file (find_uproject, use_project, deploy_pattern, engine_path_clash, engine_check_line)
/// and what ORCH_SANDBOX switches off. orch_test.py's test_an_old_engine_path_is_refused, plus the cases around it.
/// </summary>
public sealed class ProjectTests : IDisposable
{
    private const string OLD_BUILD = "\"C:/Program Files/Epic Games/UE_98.6/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"C:/x/MyGame.uproject\"";

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    private void WriteProject(string association)
    {
        File.WriteAllText(Path.Combine(h.Project, "MyGame.uproject"), "{\"EngineAssociation\": \"" + association + "\"}");
    }

    [Fact]
    public void AnOldEnginePathIsRefused()
    {
        WriteProject("98.7");
        var why = h.Orch.engine_path_clash(OLD_BUILD);
        Assert.NotNull(why);
        Assert.Equal("ORCHESTRATOR: refusing a command that runs MyGame.uproject through UE_98.6, but the project is on 98.7. Your command was NOT run. "
            + "Use the engine the project asks for, e.g. the UE_98.7 folder.", why);
        Assert.Null(h.Orch.engine_path_clash(OLD_BUILD.Replace("UE_98.6", "UE_98.7")));
        Assert.Null(h.Orch.engine_path_clash(OLD_BUILD.Replace("MyGame.uproject", "Other.uproject")));
        WriteProject("{1234-ABCD}");
        Assert.Null(h.Orch.engine_path_clash(OLD_BUILD));
    }

    [Fact]
    public void TheHookDeniesABuildThroughAnotherEngine()
    {
        WriteProject("98.7");
        var res = h.Bash(100, OLD_BUILD);
        Assert.True(OrchHarness.Denied(res), OrchHarness.Dump(res));
        Assert.Contains("through UE_98.6", OrchHarness.Dump(res));
        Assert.Empty(h.Active());
    }

    [Fact]
    public void TheEngineCheckNamesAMissingEngine()
    {
        WriteProject("98.7");
        var empty = Directory.CreateDirectory(Path.Combine(h.Project, "nowhere")).FullName;
        h.Env.Vars["ProgramData"] = empty;
        h.Env.Vars["ProgramFiles"] = empty;
        Assert.Equal("ENGINE CHECK: MyGame.uproject needs Unreal Engine 98.7 and this machine does not have it. Tell the user before any build, "
            + "editor launch or asset save: install 98.7 from the Epic Games Launcher (Library > Engine Versions > +) or set UE_ROOT to it, "
            + "close any editor of the old version, then rebuild.", h.Orch.engine_check_line());
        var engine = WriteEngine(Path.Combine(h.Project, "UE"), 98, 7);
        h.Env.Vars["UE_ROOT"] = engine;
        Assert.Equal("", h.Orch.engine_check_line());
        Assert.Contains(engine, h.Orch.Paths.Info.EngineRoots(h.Env.GetEnv));
        h.Env.Vars.Remove("UE_ROOT");
        h.Env.Vars["ORCH_SANDBOX"] = "1";
        Assert.Equal("", h.Orch.engine_check_line());
        h.Env.Vars.Remove("ORCH_SANDBOX");
        File.Delete(Path.Combine(h.Project, "MyGame.uproject"));
        Assert.Equal("", h.Orch.engine_check_line());
    }

    [Fact]
    public void TheSessionBriefCarriesTheEngineCheck()
    {
        WriteProject("98.7");
        var empty = Directory.CreateDirectory(Path.Combine(h.Project, "nowhere")).FullName;
        h.Env.Vars["ProgramData"] = empty;
        h.Env.Vars["ProgramFiles"] = empty;
        var res = h.RunHook(100, "SessionStart", new PyDict { ["session_id"] = "s100" });
        Assert.Contains("ENGINE CHECK: MyGame.uproject needs Unreal Engine 98.7", OrchHarness.Dump(res));
    }

    /// <summary>orch_test.py's test_engine_check_finds_the_engine_the_project_asks_for, with no registry entry (EngineCheckTests passes a fake registry reader).</summary>
    [Fact]
    public void TheEngineCheckFindsTheEngineTheProjectAsksFor()
    {
        var folder = Directory.CreateDirectory(Path.Combine(h.Project, "ec")).FullName;
        var project = Path.Combine(folder, "MyGame.uproject");
        File.WriteAllText(project, "{\"EngineAssociation\": \"98.6\"}");
        var programData = Directory.CreateDirectory(Path.Combine(folder, "data")).FullName;
        var launcher = Directory.CreateDirectory(Path.Combine(programData, "Epic", "UnrealEngineLauncher")).FullName + "\\LauncherInstalled.dat";
        var programFiles = Directory.CreateDirectory(Path.Combine(folder, "files")).FullName;
        var env = new Dictionary<string, string> { ["ProgramData"] = programData, ["ProgramFiles"] = programFiles };
        string? Get(string name) => env.GetValueOrDefault(name);
        var oldEngine = WriteEngine(Path.Combine(folder, "UE_old"), 98, 5);
        File.WriteAllText(launcher, "{\"InstallationList\": [{\"AppName\": \"UE_98.6\", \"InstallLocation\": " + PyJson.Dumps(oldEngine) + "}]}");
        var (code, line) = EngineCheck.Check(project, Get, NoRegistry);
        Assert.Equal(EngineCheck.EXIT_MISSING, code);
        Assert.Equal("ENGINE CHECK: MyGame.uproject needs Unreal Engine 98.6 and this machine does not have it (the Epic Games Launcher lists it at "
            + oldEngine + ", which holds Unreal Engine 98.5.0). Tell the user before any build, editor launch or asset save: install 98.6 from the "
            + "Epic Games Launcher (Library > Engine Versions > +) or set UE_ROOT to it, close any editor of the old version, then rebuild.", line);
        var newEngine = WriteEngine(Path.Combine(folder, "UE_new"), 98, 6, 1);
        File.WriteAllText(launcher, "{\"InstallationList\": [{\"AppName\": \"UE_98.6\", \"InstallLocation\": " + PyJson.Dumps(newEngine) + "}]}");
        (code, line) = EngineCheck.Check(project, Get, NoRegistry);
        Assert.Equal((EngineCheck.EXIT_FOUND, "Engine OK: MyGame.uproject needs 98.6; Unreal Engine 98.6.1 is at " + newEngine + " (the Epic Games Launcher)."), (code, line));
        Assert.Equal(newEngine, EngineCheck.EngineRoot(project, Get, NoRegistry));
        File.Delete(launcher);
        var defaultFolder = WriteEngine(Path.Combine(programFiles, "Epic Games", "UE_98.6"), 98, 6);
        Assert.Equal(defaultFolder, EngineCheck.EngineRoot(project, Get, NoRegistry));
        env["UE_ROOT"] = oldEngine;
        Assert.Equal(oldEngine, EngineCheck.EngineRoot(project, Get, NoRegistry));
        Assert.Equal(EngineCheck.EXIT_FOUND, EngineCheck.Check(project, Get, NoRegistry).Code);
        env["UE_ROOT"] = Path.Combine(folder, "nothing");
        Assert.Equal(defaultFolder, EngineCheck.EngineRoot(project, Get, NoRegistry));
        File.WriteAllText(project, "{\"EngineAssociation\": \"{0000-ORCH-TEST}\"}");
        Assert.Equal(EngineCheck.EXIT_MISSING, EngineCheck.Check(project, Get, NoRegistry).Code);
        File.WriteAllText(project, "{}");
        Assert.Equal(EngineCheck.EXIT_UNKNOWN, EngineCheck.Check(project, Get, NoRegistry).Code);
        Assert.Equal(EngineCheck.EXIT_UNKNOWN, EngineCheck.Check(Path.Combine(folder, "None.uproject"), Get, NoRegistry).Code);
    }

    private static string? NoRegistry(bool localMachine, string key, string name)
    {
        return null;
    }

    private static string WriteEngine(string folder, int major, int minor, int patch = 0)
    {
        Directory.CreateDirectory(Path.Combine(folder, "Engine", "Build"));
        File.WriteAllText(Path.Combine(folder, "Engine", "Build", "Build.version"),
            "{\"MajorVersion\": " + major + ", \"MinorVersion\": " + minor + ", \"PatchVersion\": " + patch + "}");
        return folder;
    }

    [Fact]
    public void NamesComeFromTheProjectFile()
    {
        var p = new OrchProject(@"C:\w", @"C:\w\Big Game.uproject");
        Assert.Equal("Big Game", p.Name);
        Assert.Equal("Big GameEditor", p.EditorTarget);
        Assert.Matches(p.RxUproject, "UnrealEditor.exe \"C:/w/Big Game.uproject\" -log");
        Assert.DoesNotMatch(p.RxUproject, "UnrealEditor.exe C:/w/OtherBig Game.uproject");
        Assert.Matches(p.RxGameProcess, "big gameserver-win64-shipping.exe");
        Assert.DoesNotMatch(p.RxGameProcess, "x big game.exe");
        Assert.True(p.NamedLikeGame("big gameclient.exe"));
        Assert.Equal("test", Classifier.ClassifyCommand("& \"C:/b/Big GameClient.exe\" -log", null, p).Category);
        Assert.Equal("editor", Classifier.ClassifyCommand("taskkill /IM \"Big Game.exe\"", null, p).Category);
    }

    [Fact]
    public void WithNoProjectFileNoProcessIsTheProjects()
    {
        var p = new OrchProject(@"C:\w", "");
        Assert.Equal("", p.Name);
        Assert.False(p.NamedLikeGame("anything.exe"));
        Assert.DoesNotMatch(p.RxUproject, "UnrealEditor.exe C:/w/MyGame.uproject");
        Assert.Null(UnrealProcesses.Kind("mygame.exe", "", p));
        Assert.Null(Classifier.ClassifyCommand("& C:/b/MyGameClient.exe", null, p).Category);
        Assert.Equal("editor", Classifier.ClassifyCommand("taskkill /IM UnrealEditor.exe", null, p).Category);
        var snap = new Snapshot([new Proc(50, 1, "unrealeditor.exe", 1, "UnrealEditor.exe C:/w/MyGame.uproject")]);
        Assert.Empty(UnrealProcesses.EditorPids(snap, p));
    }

    [Fact]
    public void TheProjectFileIsFoundInTheRoot()
    {
        var root = Directory.CreateDirectory(Path.Combine(h.Project, "root")).FullName;
        Assert.Equal("", OrchProject.FindUproject(root, null));
        File.WriteAllText(Path.Combine(root, "One.uproject"), "{}");
        Assert.Equal(Path.Combine(root, "One.uproject"), OrchProject.FindUproject(root, null));
        File.WriteAllText(Path.Combine(root, "Two.uproject"), "{}");
        Assert.Equal("", OrchProject.FindUproject(root, null));
        Assert.Equal(Path.Combine(root, "Sub", "Three.uproject"), OrchProject.FindUproject(root, @"Sub\Three.uproject"));
    }

    [Fact]
    public void TheDeployPatternCanBeReplaced()
    {
        var standard = new OrchProject(@"C:\w", "");
        Assert.Matches(standard.RxDeploy, "butler push build/ me/game:win");
        Assert.DoesNotMatch(standard.RxDeploy, "ship-it.ps1");
        Assert.Matches(new OrchProject(@"C:\w", "", @"ship-it\.ps1").RxDeploy, "SHIP-IT.ps1 -now");
        Assert.Matches(new OrchProject(@"C:\w", "", "(unclosed").RxDeploy, "tools/deploy.cmd");
    }

    [Fact]
    public void TheSandboxStartsNothingAndAsksNoEditor()
    {
        h.Env.Vars.Remove("ORCH_NO_DAEMON");
        h.Env.Vars["ORCH_SANDBOX"] = "1";
        Assert.Equal(0, h.Cli(null, "status").Code);
        Assert.Empty(h.Env.Launches);
        var env = new SandboxOnly();
        Assert.True(env.IsSandbox);
        Assert.Null(env.EditorExec("print(1)", new OrchProject(@"C:\w", "")));
    }

    private sealed class SandboxOnly : OrchEnvironment
    {
        public override string? GetEnv(string name)
        {
            return name == "ORCH_SANDBOX" ? "1" : null;
        }
    }
}
