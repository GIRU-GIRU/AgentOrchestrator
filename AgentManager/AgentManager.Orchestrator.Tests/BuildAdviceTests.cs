using System.Globalization;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>orch_test.py's checks for BUILD NOT NEEDED: a project tree and a UBT log in which a full build started an hour ago.</summary>
public sealed class BuildAdviceTests : IDisposable
{
    private const string FULL_BUILD = "\"C:\\UE\\Engine\\Binaries\\DotNET\\UnrealBuildTool\\UnrealBuildTool.dll\" MyGameEditor Win64 Development -Project={project} -waitmutex";

    private const string SINGLEFILE = "\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 Development -Project={project} -waitmutex -singlefile=\"C:\\x\\A.cpp\"";

    private const string BACKUP = "Log-backup-2025.04.24-15.13.55.txt";

    private const string STAMPS = "Intermediate/Build/Win64/MyGameEditor/MyGameEditor.uhttimestamps";

    private static readonly string[] TREE =
    [
        "MyGame.uproject", "Source/MyGame/A.cpp", "Source/MyGame/Readme.md", "Shaders/Private/B.usf", "Plugins/Foo/Foo.uplugin",
        "Plugins/Foo/Source/Foo/F.cpp", "Plugins/Foo/Binaries/Win64/Foo.dll", "Plugins/Foo/Intermediate/Gen/F.gen.cpp", "Plugins/Foo/Content/Audio/x.h",
        "Plugins/Nest/Inner/Inner.uplugin", "Plugins/Nest/Inner/Source/G.cpp", "Plugins/Deep/A/B/C/D/Source/H.cpp", STAMPS,
    ];

    private readonly OrchHarness h = new();

    private readonly DateTime _started;

    private readonly DateTime _before;

    private readonly DateTime _after;

    public BuildAdviceTests()
    {
        var now = DateTime.UtcNow;
        _started = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, DateTimeKind.Utc).AddHours(-1);
        _before = _started.AddSeconds(-500);
        _after = _started.AddSeconds(600);
        Directory.CreateDirectory(h.Paths.UbtLogDir);
        foreach (var relative in TREE)
        {
            var path = Full(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, _before);
        }
        foreach (var folder in Directory.GetDirectories(h.Project, "*", SearchOption.AllDirectories).Append(h.Project))
        {
            Directory.SetLastWriteTimeUtc(folder, _before);
        }
        WriteLog("Log.txt");
    }

    public void Dispose()
    {
        h.Dispose();
    }

    private string Full(string relative)
    {
        return Path.Combine(h.Project, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private void WriteLog(string name, string command = FULL_BUILD, string? result = "Succeeded", string? total = "30.00", DateTime? started = null)
    {
        var lines = new List<string>
        {
            "Log started at 11/02/2026 22:53:49 (" + (started ?? _started).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + ")",
            "Configuration will be read from:",
            "Command line: " + command.Replace("{project}", Path.Combine(h.Project, "MyGame.uproject")),
            "Log file: x",
            "Building MyGameEditor...",
            "",
        };
        if (result is not null)
        {
            lines.Add("Result: " + result);
        }
        if (total is not null)
        {
            lines.Add("Total execution time: " + total + " seconds");
        }
        File.WriteAllText(Path.Combine(h.Paths.UbtLogDir, name), string.Join("\r\n", lines) + "\r\n");
    }

    private void Touch(string relative, DateTime? when = null)
    {
        File.SetLastWriteTimeUtc(Full(relative), when ?? _after);
    }

    private string Line()
    {
        return h.Orch.build_not_needed_line();
    }

    private string Expected()
    {
        return "BUILD NOT NEEDED: no source changed since the full MyGameEditor build that started " + _started.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            + ". Skip the build; keep or cancel this grant as you need.";
    }

    [Fact]
    public void AFullBuildWithNothingNewerCoversTheTree()
    {
        Assert.Equal(Expected(), Line());
        Touch("Source/MyGame/Readme.md");
        Assert.Equal(Expected(), Line());
        foreach (var ignored in new[] { "Plugins/Foo/Binaries/Win64/Foo.dll", "Plugins/Foo/Intermediate/Gen/F.gen.cpp", "Plugins/Foo/Content/Audio/x.h" })
        {
            Touch(ignored);
        }
        Assert.Equal(Expected(), Line());
    }

    [Fact]
    public void TheNewestFullBuildIsNamedAndASingleFileRunDoesNotHideIt()
    {
        WriteLog(BACKUP, started: _started.AddSeconds(-900));
        Assert.Equal(Expected(), Line());
        WriteLog(BACKUP);
        WriteLog("Log.txt", SINGLEFILE);
        Assert.Equal(Expected(), Line());
    }

    [Theory]
    [InlineData("Source/MyGame/A.cpp")]
    [InlineData("Shaders/Private/B.usf")]
    [InlineData("Plugins/Foo/Foo.uplugin")]
    [InlineData("Plugins/Foo/Source/Foo/F.cpp")]
    [InlineData("Plugins/Nest/Inner/Inner.uplugin")]
    [InlineData("Plugins/Nest/Inner/Source/G.cpp")]
    [InlineData("MyGame.uproject")]
    public void SilentWhenSourceChanged(string relative)
    {
        Touch(relative);
        Assert.Equal("", Line());
    }

    [Fact]
    public void SilentForAnEditMadeWhileThatBuildRan()
    {
        Touch("Source/MyGame/A.cpp", _started.AddSeconds(5));
        Assert.Equal("", Line());
    }

    [Theory]
    [InlineData("Source/MyGame/A.cpp")]
    [InlineData("Plugins/Foo/Source/Foo/F.cpp")]
    public void SilentWhenASourceFileWasDeleted(string relative)
    {
        File.Delete(Full(relative));
        Assert.Equal("", Line());
    }

    [Fact]
    public void SilentWhenAFileArrivedWithAnOldTime()
    {
        var moved = Full("Source/MyGame/Moved.cpp");
        File.WriteAllText(moved, "");
        File.SetLastWriteTimeUtc(moved, _before);
        Assert.Equal("", Line());
    }

    [Theory]
    [InlineData("Source")]
    [InlineData("Shaders")]
    public void SilentWhenARootCannotBeWalked(string name)
    {
        Directory.Delete(Full(name), true);
        Assert.Equal("", Line());
    }

    [Fact]
    public void SilentWhenTheLogCannotProveIt()
    {
        WriteLog("Log.txt", result: "Failed (OtherCompilationError)");
        Assert.Equal("", Line());
        WriteLog("Log.txt", result: null, total: null);
        Assert.Equal("", Line());
        WriteLog("Log.txt", total: null);
        Assert.Equal("", Line());
        WriteLog(BACKUP, started: _started.AddSeconds(-900));
        WriteLog("Log.txt", result: "Failed (OtherCompilationError)");
        Assert.Equal("", Line());
        File.Delete(Path.Combine(h.Paths.UbtLogDir, BACKUP));
        WriteLog("Log.txt", SINGLEFILE);
        Assert.Equal("", Line());
        WriteLog(BACKUP, SINGLEFILE);
        Assert.Equal("", Line());
        File.WriteAllText(Path.Combine(h.Paths.UbtLogDir, "Log.txt"), "Log started at nonsense\n");
        Assert.Equal("", Line());
    }

    [Theory]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameServer Win64 Development -Project={project} -waitmutex")]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 DebugGame -Project={project} -waitmutex")]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 Development -Project=C:\\Other\\Work\\MyGame.uproject")]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 Development")]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 Development -Project={project} -NoLink")]
    [InlineData("\"C:\\UE\\Other.dll\" MyGameEditor Win64 Development -Project={project}")]
    [InlineData("\"C:\\UE\\UnrealBuildTool.dll\" MyGameEditor Win64 Development -Project={project} -Module=MyGame")]
    public void SilentForAnythingButAPlainFullBuildOfThisProject(string command)
    {
        WriteLog("Log.txt", command);
        Assert.Equal("", Line());
    }

    [Fact]
    public void SilentWithNoLog()
    {
        WriteLog(BACKUP);
        File.Delete(Path.Combine(h.Paths.UbtLogDir, "Log.txt"));
        Assert.Equal("", Line());
        Directory.Delete(h.Paths.UbtLogDir, true);
        Assert.Equal("", Line());
    }

    [Fact]
    public void GeneratedHeadersDecideToo()
    {
        Touch(STAMPS, _started.AddSeconds(5));
        Assert.Equal(Expected(), Line());
        Touch(STAMPS);
        Assert.Equal("", Line());
        File.Delete(Full(STAMPS));
        Assert.Equal("", Line());
    }

    [Fact]
    public void ItOnlyAdvises()
    {
        var (code, text) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        Assert.Equal(0, code);
        Assert.StartsWith("BUILD NOT NEEDED: ", text.TrimEnd().Split('\n')[^1]);
        Assert.Single(h.Active("Build"));

        var (queuedCode, queued) = h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B", "--wait", "0");
        Assert.Equal(3, queuedCode);
        Assert.StartsWith("BUILD NOT NEEDED: ", queued.TrimEnd().Split('\n')[^1]);
        Assert.Contains("WAITING #1", queued);

        Assert.DoesNotContain("BUILD NOT NEEDED", h.Cli(300, "acquire", "--kind", "PIE", "--purpose", "C", "--wait", "0").Out);

        h.Cli(100, "finish", "--evidence", "x");
        var (againCode, again) = h.Cli(200, "acquire", "--id", queued.Split("id=")[1][..8], "--wait", "0");
        Assert.Equal(0, againCode);
        Assert.Contains("GRANTED", again);
        Assert.Contains("BUILD NOT NEEDED", again);
        h.Cli(200, "finish", "--evidence", "x");

        var (pieCode, pie) = h.Cli(300, "acquire", "--kind", "PIE", "--purpose", "C", "--wait", "0");
        Assert.Equal(0, pieCode);
        Assert.DoesNotContain("BUILD NOT NEEDED", pie);

        Touch("Source/MyGame/A.cpp");
        h.Cli(300, "finish", "--evidence", "x");
        var (changedCode, changed) = h.Cli(100, "acquire", "--kind", "Build", "--purpose", "A", "--wait", "0");
        Assert.Equal(0, changedCode);
        Assert.DoesNotContain("BUILD NOT NEEDED", changed);
        Assert.False(OrchHarness.Denied(h.Bash(200, "ls")));
    }

    [Fact]
    public void AWalkOfTwoThousandFilesStaysCheap()
    {
        var folder = Full("Source/MyGame");
        for (var i = 0; i < 2000; i++)
        {
            var path = Path.Combine(folder, "F" + i.ToString(CultureInfo.InvariantCulture) + ".h");
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, _before);
        }
        Directory.SetLastWriteTimeUtc(folder, _before);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var line = Line();
        watch.Stop();
        Assert.NotEqual("", line);
        Assert.True(watch.ElapsedMilliseconds < 1000, watch.ElapsedMilliseconds + " ms");
    }
}
