using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// The engine check's registrations and the refusal of a build through another engine's folder, beside ProjectTests' cases. Every
/// file and registry value is a fake: nothing reads this machine's engines.
/// </summary>
public sealed class EngineCheckTests : IDisposable
{
    private readonly OrchHarness h = new();
    private readonly string _folder;
    private readonly string _project;
    private readonly Dictionary<(bool LocalMachine, string Key, string Name), string> _registry = [];
    private readonly Dictionary<string, string> _env;

    public EngineCheckTests()
    {
        _folder = Directory.CreateDirectory(Path.Combine(h.Project, "engines")).FullName;
        _project = Path.Combine(h.Project, "MyGame.uproject");
        var empty = Directory.CreateDirectory(Path.Combine(_folder, "nowhere")).FullName;
        _env = new Dictionary<string, string> { ["ProgramData"] = empty, ["ProgramFiles"] = empty };
    }

    public void Dispose()
    {
        h.Dispose();
    }

    private void Association(string association)
    {
        File.WriteAllText(_project, "\ufeff{\"FileVersion\": 3, \"EngineAssociation\": \"" + association + "\"}");
    }

    private string Engine(string name, int major, int minor, int patch = 0)
    {
        var folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.Combine(folder, "Engine", "Build"));
        File.WriteAllText(Path.Combine(folder, "Engine", "Build", "Build.version"),
            "{\"MajorVersion\": " + major + ", \"MinorVersion\": " + minor + ", \"PatchVersion\": " + patch + "}");
        return folder;
    }

    private void Launcher(params (string App, string Folder)[] installs)
    {
        var list = Directory.CreateDirectory(Path.Combine(_env["ProgramData"], "Epic", "UnrealEngineLauncher")).FullName;
        var entries = installs.Select(i => (object?)new PyDict { ["AppName"] = i.App, ["InstallLocation"] = i.Folder }).ToList();
        File.WriteAllText(Path.Combine(list, "LauncherInstalled.dat"), PyJson.Dumps(new PyDict { ["InstallationList"] = entries }));
    }

    private string? Get(string name)
    {
        return _env.GetValueOrDefault(name);
    }

    private string? Registry(bool localMachine, string key, string name)
    {
        return _registry.GetValueOrDefault((localMachine, key, name));
    }

    private (int Code, string Line) Check()
    {
        return EngineCheck.Check(_project, Get, Registry);
    }

    [Fact]
    public void OneFolderListedTwiceIsNamedOnce()
    {
        Association("98.9");
        var empty = Directory.CreateDirectory(Path.Combine(_folder, "Nothing")).FullName;
        Launcher(("UE_98.9", empty), ("UE_98.9", empty.ToUpperInvariant() + "\\"));

        var line = Check().Line;
        Assert.Contains("(the Epic Games Launcher lists it at " + empty + ", which holds no engine)", line);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(line, "lists it at"));
    }

    [Fact]
    public void TheOldLauncherKeyAndTheSourceBuildsKeyAreRead()
    {
        Association("98.9");
        var legacy = Engine("Legacy", 98, 9);
        _registry[(true, EngineCheck.LEGACY_LAUNCHER_KEY + "\\98.9", "InstalledDirectory")] = legacy;
        Assert.Equal(legacy, EngineCheck.EngineRoot(_project, Get, Registry));
        Assert.EndsWith("(the old launcher registry key).", Check().Line);

        Association("{5E1E3E1A-0000-0000-0000-000000000000}");
        Assert.Null(EngineCheck.EngineRoot(_project, Get, Registry));
        var (code, line) = Check();
        Assert.Equal(EngineCheck.EXIT_MISSING, code);
        Assert.StartsWith("ENGINE CHECK: MyGame.uproject needs the source engine build registered as {5E1E3E1A-0000-0000-0000-000000000000} and this "
            + "machine has none under HKCU\\Software\\Epic Games\\Unreal Engine\\Builds.", line);

        var source = Engine("Source", 98, 8);
        _registry[(false, EngineCheck.SOURCE_BUILDS_KEY, "{5E1E3E1A-0000-0000-0000-000000000000}")] = source;
        Assert.Equal(source, EngineCheck.EngineRoot(_project, Get, Registry));
        Assert.Equal(EngineCheck.EXIT_FOUND, Check().Code);
    }

    [Fact]
    public void AnEntryHoldingAnotherVersionIsRefusedAndNamed()
    {
        Association("98.9");
        var stale = Engine("Stale", 98, 8, 1);
        Launcher(("UE_98.9", stale));

        Assert.Null(EngineCheck.EngineRoot(_project, Get, Registry));
        var (code, line) = Check();
        Assert.Equal(EngineCheck.EXIT_MISSING, code);
        Assert.Contains("(the Epic Games Launcher lists it at " + stale + ", which holds Unreal Engine 98.8.1)", line);
    }

    [Fact]
    public void AProjectFileThatCannotBeReadIsNoAssociationAndNoWarning()
    {
        Assert.Equal("", EngineCheck.AssociationOf(_project));
        Assert.Equal(EngineCheck.EXIT_UNKNOWN, Check().Code);
        File.WriteAllText(_project, "{not json");
        Assert.Equal("", EngineCheck.AssociationOf(_project));
        Assert.Equal(EngineCheck.EXIT_UNKNOWN, Check().Code);
        File.WriteAllText(_project, "{\"EngineAssociation\": 59}");
        Assert.Equal("", EngineCheck.AssociationOf(_project));
        Assert.Equal(EngineCheck.EXIT_UNKNOWN, Check().Code);
    }

    [Fact]
    public void ABuildThroughAnotherEnginesFolderIsRefusedInEveryPathForm()
    {
        Association("98.9");
        var project = h.Project.Replace('\\', '/');
        var old = "\"C:/Program Files/Epic Games/UE_98.8/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"" + project
            + "/MyGame.uproject\" -waitmutex";
        Assert.True(OrchHarness.Denied(h.Bash(200, old)));
        Assert.Empty(h.Active());

        var gitBash = "/" + char.ToLowerInvariant(project[0]) + project[2..];
        Assert.True(OrchHarness.Denied(h.Bash(200, "\"/c/Program Files/Epic Games/UE_98.8/Engine/Binaries/Win64/UnrealEditor.exe\" " + gitBash
            + "/MyGame.uproject -game")));
        Assert.Contains("through UE_98.7, UE_98.8,", h.Orch.engine_path_clash(old.Replace("Build.bat\"", "Build.bat\" -Engine=UE_98.7"))!);
    }

    [Fact]
    public void TheRightEngineOrAReaderIsNotRefused()
    {
        Association("98.9");
        var project = h.Project.Replace('\\', '/');
        Assert.False(OrchHarness.Denied(h.Bash(200, "\"C:/Program Files/Epic Games/UE_98.9/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development "
            + "-Project=\"" + project + "/MyGame.uproject\" -waitmutex")));
        h.Post(200);
        Assert.False(OrchHarness.Denied(h.Bash(200, "grep -n UE_98.8 " + project + "/MyGame.uproject")));
        Assert.Contains("through UE_98.10,", h.Orch.engine_path_clash("UE_98.10 " + project + "/MyGame.uproject")!);
        Assert.Contains("UE_98.8", h.Orch.engine_path_clash("UE_98.8 UE_98.9.1 " + project + "/MyGame.uproject")!);
    }
}
