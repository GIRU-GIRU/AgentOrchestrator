using AgentManager.Core;
using AgentManager.Core.Model;
using AgentManager.Core.Orchestration;

namespace AgentManager.Tests;

public sealed class LaneProgressTests
{
    private const string STATE_DIR = @"C:\Work\Game\Saved\Orchestration";

    private static readonly DateTimeOffset START = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static readonly string[] FULL_BUILD_HEAD =
    [
        "Log started at 12/02/2026 10:00:00 (2026-12-02T10:00:00Z)",
        @"Command line: ""C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\DotNET\UnrealBuildTool\UnrealBuildTool.dll"" GameEditor Win64 Development -Project=C:\Work\Game\Game.uproject -waitmutex",
        "Building GameEditor...",
        "Using Unreal Build Accelerator local executor to run 54 action(s)",
    ];

    private static UbtRun Parse(IEnumerable<string> lines, DateTimeOffset? lastWrite = null)
    {
        return UbtLog.Parse(lines, lastWrite ?? START.AddMinutes(1))!;
    }

    [Fact]
    public void AFullBuildReadsItsTargetActionsAndTheActionItIsOn()
    {
        var run = Parse([.. FULL_BUILD_HEAD, "[1/54] Compile [x64] Module.NetCore.cpp [NoUba]", "[2/54] Compile [x64] Module.Game.17.cpp [NoUba]"]);

        Assert.True(run.IsFull);
        Assert.Equal("GameEditor Win64 Development", run.Target);
        Assert.Equal(START, run.StartedAt);
        Assert.Equal(2, run.Done);
        Assert.Equal(54, run.Total);
        Assert.Equal("Compile [x64] Module.Game.17.cpp", run.Current);
        Assert.True(run.IsRunningAt(START.AddMinutes(2)));
        Assert.Equal(ProgressOutcome.Running, run.ToProgress("Parser").Outcome);
    }

    [Fact]
    public void TheCountIsKnownBeforeTheFirstActionEnds()
    {
        var run = Parse(FULL_BUILD_HEAD);

        Assert.Equal(0, run.Done);
        Assert.Equal(54, run.Total);
    }

    [Fact]
    public void AResultEndsTheRunAtItsExecutionTime()
    {
        var run = Parse([.. FULL_BUILD_HEAD, "[54/54] WriteMetadata GameEditor.target", "Result: Succeeded", "Total execution time: 172.90 seconds"]);

        var progress = run.ToProgress(null);
        Assert.Equal(ProgressOutcome.Succeeded, progress.Outcome);
        Assert.Equal(START.AddSeconds(172.9), progress.EndedAt);
        Assert.False(run.IsRunningAt(START.AddMinutes(2)));
    }

    [Fact]
    public void AFailedBuildSaysItsFirstError()
    {
        var run = Parse([.. FULL_BUILD_HEAD, "[3/54] Compile [x64] Widget.cpp", @"C:\Work\Game\Source\Game\Widget.cpp(10,1): error C2065: 'Bad': undeclared identifier", "Result: Failed (OtherCompilationError)"]);

        var progress = run.ToProgress(null);
        Assert.Equal(ProgressOutcome.Failed, progress.Outcome);
        Assert.Equal("Widget.cpp:10: 'Bad': undeclared identifier", progress.Detail);
    }

    /// <summary>A failed build's first error line in the shape UBT writes it, and the other shapes an error takes.</summary>
    [Theory]
    [InlineData(@"C:\Work\Game\Source\Game\Foo.cpp(33,8): error C2084: function 'int `anonymous-namespace'::Bar(int)' already has a body",
        "Foo.cpp:33: function 'int `anonymous-namespace'::Bar(int)' already has a body")]
    [InlineData(@"C:\Work\Game\Intermediate\Build\Win64\GameEditor\GameEditor.uhtmanifest(1): Error: Two headers with the same name is not allowed.",
        "GameEditor.uhtmanifest:1: Two headers with the same name is not allowed.")]
    [InlineData(@"Module.Game.1.cpp.obj : error LNK2019: unresolved external symbol ""void __cdecl Foo(void)""",
        @"Module.Game.1.cpp.obj: unresolved external symbol ""void __cdecl Foo(void)""")]
    [InlineData(@"C:\Work\Game\Source\Game\Widget.h(12): fatal error C1083: Cannot open include file: 'Missing.h': No such file or directory",
        "Widget.h:12: Cannot open include file: 'Missing.h': No such file or directory")]
    public void ABuildFailureIsItsFirstErrorAsFileLineMessage(string line, string shown)
    {
        var run = Parse([.. FULL_BUILD_HEAD, "[3/54] Compile [x64] Widget.cpp", line, "Result: Failed (OtherCompilationError)"]);

        Assert.Equal(shown, run.ToProgress(null).Detail);
    }

    [Fact]
    public void AFailedBuildWithNoErrorLineSaysNothingMore()
    {
        Assert.Null(Parse([.. FULL_BUILD_HEAD, "Result: Failed (OtherCompilationError)"]).ToProgress(null).Detail);
    }

    [Fact]
    public void ANothingToDoBuildSucceedsWithNoActions()
    {
        var run = Parse([FULL_BUILD_HEAD[0], FULL_BUILD_HEAD[1], "Target is up to date", "Result: Succeeded", "Total execution time: 3.10 seconds"]);

        Assert.Equal(0, run.Total);
        Assert.Contains("up to date", run.ToProgress(null).Detail);
    }

    [Theory]
    [InlineData("-singlefile=C:\\Work\\Game\\Source\\Game\\Widget.cpp")]
    [InlineData("-Mode=UnrealHeaderTool")]
    public void ACompileCheckOrAHeaderPassIsNotABuild(string flag)
    {
        var run = Parse([FULL_BUILD_HEAD[0], FULL_BUILD_HEAD[1] + " " + flag, "[1/1] Compile [x64] Widget.cpp"]);

        Assert.False(run.IsFull);
        Assert.Empty(LaneProgressRules.Combine(run, null, null, START));
    }

    [Fact]
    public void AnUnfinishedLogLeftForLongIsNotRunning()
    {
        var run = Parse(FULL_BUILD_HEAD, START);

        var later = START + UbtRun.STALE_AFTER + TimeSpan.FromSeconds(1);
        Assert.False(run.IsRunningAt(later));
        Assert.Empty(LaneProgressRules.Combine(run, null, null, later));
    }

    [Fact]
    public void TheReaderFollowsTheLogAndStartsOverOnANewRun()
    {
        var folder = Directory.CreateTempSubdirectory("am-ubt-");
        try
        {
            var path = Path.Combine(folder.FullName, "Log.txt");
            File.WriteAllLines(path, [.. FULL_BUILD_HEAD, "[1/54] Compile [x64] A.cpp"]);
            var reader = new UbtLog.Reader([path, Path.Combine(folder.FullName, "missing.txt")]);
            Assert.Equal(1, reader.Poll()!.Done);

            File.AppendAllText(path, "[2/54] Compile [x64] B.cpp\n[3/54] Comp");
            var run = reader.Poll()!;
            Assert.Equal(2, run.Done);

            File.AppendAllText(path, "ile [x64] C.cpp\n");
            Assert.Equal("Compile [x64] C.cpp", reader.Poll()!.Current);

            File.WriteAllLines(path, ["Log started at 12/02/2026 11:00:00 (2026-12-02T11:00:00Z)", FULL_BUILD_HEAD[1], "Using Unreal Build Accelerator local executor to run 9 action(s)", "[1/9] Compile [x64] D.cpp", "[2/9] Compile [x64] E.cpp", "[3/9] Compile [x64] F.cpp", "[4/9] Compile [x64] G.cpp"]);
            run = reader.Poll()!;
            Assert.Equal(START.AddHours(1), run.StartedAt);
            Assert.Equal(4, run.Done);
            Assert.Equal(9, run.Total);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void TheReaderFollowsALogItsWriterKeepsOpenAndTimesItByGrowth()
    {
        var folder = Directory.CreateTempSubdirectory("am-ubt-open-");
        try
        {
            var path = Path.Combine(folder.FullName, "Log.txt");
            using (var writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)))
            {
                foreach (var line in FULL_BUILD_HEAD)
                {
                    writer.WriteLine(line);
                }

                writer.Flush();
                var reader = new UbtLog.Reader([path]);
                Assert.Equal(54, reader.Poll(START)!.Total);

                writer.WriteLine("[1/54] Compile [x64] A.cpp");
                writer.Flush();
                var later = START + UbtRun.STALE_AFTER + TimeSpan.FromMinutes(5);
                var run = reader.Poll(later)!;
                Assert.Equal(1, run.Done);
                Assert.Equal(later, run.LastWriteAt);
                Assert.True(run.IsRunningAt(later.AddMinutes(1)));

                Assert.Equal(later, reader.Poll(later.AddMinutes(3))!.LastWriteAt);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void TheLaneHolderNamesWhoBuildsAndAPlainBuildStillShows()
    {
        var lane = new LaneEntry("agent:claude:1", "Parser pass 4", "Build", "why", START, 0, "building");
        var shown = LaneProgressRules.Combine(Parse(FULL_BUILD_HEAD), null, lane, START);
        Assert.Equal("Parser pass 4", Assert.Single(shown).By);

        var withoutLog = Assert.Single(LaneProgressRules.Combine(null, null, lane, START));
        Assert.False(withoutLog.HasCount);
        Assert.Equal(ProgressKind.Build, withoutLog.Kind);
    }

    [Fact]
    public void ALogThatEndedBeforeTheGrantIsTheLastBuildNotThisOne()
    {
        var old = Parse([.. FULL_BUILD_HEAD, "Result: Succeeded", "Total execution time: 60 seconds"]);
        var lane = new LaneEntry("agent:claude:1", "Parser", "Build", "why", START.AddHours(1), 0, "building");

        var shown = Assert.Single(LaneProgressRules.Combine(old, null, lane, START.AddHours(1)));
        Assert.Equal(ProgressOutcome.Running, shown.Outcome);
        Assert.False(shown.HasCount);
    }

    [Fact]
    public void AFinishedRunStaysAWhileAndAFailureUntilClosed()
    {
        var ended = Parse([.. FULL_BUILD_HEAD, "Result: Succeeded", "Total execution time: 60 seconds"]).ToProgress(null);
        var at = ended.EndedAt!.Value;
        Assert.True(LaneProgressRules.IsShown(ended, at.AddSeconds(10), new HashSet<string>()));
        Assert.False(LaneProgressRules.IsShown(ended, at + LaneProgressRules.SUCCESS_SHOWN_FOR, new HashSet<string>()));

        var failed = ended with { Outcome = ProgressOutcome.Failed };
        Assert.True(LaneProgressRules.IsShown(failed, at.AddMinutes(5), new HashSet<string>()));
        Assert.False(LaneProgressRules.IsShown(failed, at.AddMinutes(5), new HashSet<string> { failed.Key }));
    }

    [Fact]
    public void TimeLeftFollowsTheRateOnceThereIsEnoughToGoOn()
    {
        var progress = new LaneProgress(ProgressKind.Build, "x", null, 10, 40, null, START, null, ProgressOutcome.Running, null, "k");

        Assert.Equal(TimeSpan.FromMinutes(3), progress.Left(START.AddMinutes(1)));
        Assert.Null((progress with { Done = 2 }).Left(START.AddMinutes(1)));
        Assert.Equal(0.25, progress.Fraction);
    }
}
