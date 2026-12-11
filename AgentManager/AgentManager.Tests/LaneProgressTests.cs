using AgentManager.Core;
using AgentManager.Core.Model;
using AgentManager.Core.Orchestration;
using AgentManager.Core.Windows;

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

    private static string SyncJson(string state, int pid = 77, int done = 12, int total = 56, int resolves = 0, bool codeOnly = false, int contentLeft = 0, int codeChanged = 0, string by = "you")
    {
        return $$"""
            {"version": 1, "kind": "sync", "by": "{{by}}", "pid": {{pid}}, "codeOnly": {{(codeOnly ? "true" : "false")}}, "state": "{{state}}",
             "startedAt": 1796200000, "updatedAt": 1796200030, "endedAt": {{(state == "running" ? 0 : 1796200040)}}, "head": 2367, "total": {{total}}, "done": {{done}},
             "current": "Source/Game/Widget.cpp", "contentLeft": {{contentLeft}}, "left": 0, "resolves": {{resolves}},
             "codeChanged": {{codeChanged}}, "notices": 0, "errors": [], "summary": "synced 56 files to 2367"}
            """;
    }

    [Fact]
    public void ASyncShowsFilesDoneAndTheFileItIsOn()
    {
        var progress = DepotSync.ReadProgress(SyncJson("running"), _ => true, START)!;

        Assert.Equal(ProgressKind.Sync, progress.Kind);
        Assert.Equal(ProgressOutcome.Running, progress.Outcome);
        Assert.Equal((12, 56), (progress.Done, progress.Total));
        Assert.Contains("Widget.cpp", progress.Current);
        Assert.Equal("you", progress.By);
    }

    [Fact]
    public void ASyncWhoseProcessDiedFailed()
    {
        var progress = DepotSync.ReadProgress(SyncJson("running"), _ => false, START)!;

        Assert.Equal(ProgressOutcome.Failed, progress.Outcome);
        Assert.Equal("The sync stopped before it finished.", progress.Detail);
    }

    /// <summary>A failure is sync.py's one sentence and nothing else: no merge notices, no code files, no counts.</summary>
    [Fact]
    public void AFailedSyncSaysOnlyItsOneSentence()
    {
        var json = SyncJson("failed", resolves: 1, codeChanged: 5).Replace("synced 56 files to 2367", "Level.umap was changed here without a checkout.", StringComparison.Ordinal);
        var progress = DepotSync.ReadProgress(json, _ => false, START)!;

        Assert.Equal(ProgressOutcome.Failed, progress.Outcome);
        Assert.Equal("Level.umap was changed here without a checkout.", progress.Detail);
    }

    [Fact]
    public void ASucceededSyncThatStillLeftAResolveFailed()
    {
        Assert.Equal(ProgressOutcome.Failed, DepotSync.ReadProgress(SyncJson("succeeded", resolves: 2), _ => false, START)!.Outcome);
    }

    [Fact]
    public void ACodeOnlySyncSaysTheContentWaits()
    {
        var progress = DepotSync.ReadProgress(SyncJson("succeeded", codeOnly: true, contentLeft: 4), _ => false, START)!;

        Assert.Equal(ProgressOutcome.Succeeded, progress.Outcome);
        Assert.Contains("content waits", progress.What);
    }

    [Fact]
    public async Task AFailedSyncBarGoesOnceNothingIsBehind()
    {
        var root = Path.Combine(Path.GetTempPath(), "am-laneprog-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(root, "Saved", "Orchestration");
        Directory.CreateDirectory(Path.Combine(stateDir, "progress"));
        try
        {
            var now = DateTimeOffset.Now;
            var json = SyncJson("failed").Replace("1796200040", now.AddSeconds(-5).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(stateDir, DepotSync.PROGRESS_FILE), json, TestContext.Current.CancellationToken);
            var view = new OrchestratorView(stateDir, now, true, false, "", "", null, null, [], 0, 0, 0, 0, []);
            var behind = 3;
            var checks = 0;
            var watch = new LaneWatch(_ => { checks++; return Behind(behind) with { Resolves = 0 }; }, mayCheckDepot: true);

            Assert.Equal(ProgressOutcome.Failed, Assert.Single(Syncs(watch.Observe([view], now, false))).Outcome);
            for (var i = 0; i < 100 && checks == 0; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Single(Syncs(watch.Observe([view], now.AddSeconds(1), false)));
            Assert.Equal(1, checks);

            behind = 0;
            Assert.Single(Syncs(watch.Observe([view], now + LaneWatch.FAILED_SYNC_RECHECK, false)));
            for (var i = 0; i < 100 && checks == 1; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.Empty(Syncs(watch.Observe([view], now + LaneWatch.FAILED_SYNC_RECHECK + TimeSpan.FromSeconds(1), false)));

            var scratch = new LaneWatch(_ => { checks++; return Behind(0); }, mayCheckDepot: false);
            scratch.Observe([view], now, false);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(2, checks);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>Observe reads this machine's UBT log too, whatever the test's folder: only the sync bars are the test's.</summary>
    private static IEnumerable<LaneProgress> Syncs(IEnumerable<LaneProgress> shown) => shown.Where(p => p.Kind == ProgressKind.Sync);

    [Fact]
    public void ASyncWaitingOnAResolveIsNotClear()
    {
        Assert.False(DepotSync.ParseCheck("""{"have": 2367, "head": 2367, "files": 0, "content": 0, "code": 0, "changes": 0, "recent": [], "resolves": 1, "error": ""}""").IsClear);
        Assert.True(DepotSync.ParseCheck("""{"have": 2367, "head": 2367, "files": 0, "content": 0, "code": 0, "changes": 0, "recent": [], "resolves": 0, "error": ""}""").IsClear);
    }

    [Fact]
    public void AnAgentsSyncTakesTheLaneHoldersName()
    {
        var sync = DepotSync.ReadProgress(SyncJson("running", by: "an agent"), _ => true, START);
        var lane = new LaneEntry("agent:claude:1", "Sync bot", "Sync", "why", START, 0, "syncing from p4");

        Assert.Equal("Sync bot", Assert.Single(LaneProgressRules.Combine(null, sync, lane, START)).By);
        Assert.False(Assert.Single(LaneProgressRules.Combine(null, null, lane, START)).HasCount);
    }

    [Fact]
    public void TheCheckReadsWhatIsBehind()
    {
        var report = DepotSync.ParseCheck("""{"have": 2343, "head": 2367, "files": 56, "content": 4, "code": 25, "changes": 5, "recent": [{"change": 2367, "who": "someone", "time": 1796226958, "desc": "torch light fix"}], "notes": [], "error": ""}""");

        Assert.True(report.IsBehind);
        Assert.Equal((2343, 2367, 56, 4, 25, 5), (report.Have, report.Head, report.Files, report.Content, report.Code, report.Changes));
        Assert.Equal("someone", Assert.Single(report.Recent).Who);

        Assert.False(DepotSync.ParseCheck("""{"have": 2367, "head": 2367, "files": 0, "content": 0, "code": 0, "changes": 0, "recent": [], "error": ""}""").IsBehind);
        var failed = DepotSync.ParseCheck("""{"error": "p4 changes: connect failed"}""");
        Assert.False(failed.IsBehind);
        Assert.Contains("connect failed", failed.Error);
    }

    [Fact]
    public void AProjectWithNoSyncScriptIsNothingBehindAndRunsNothing()
    {
        var root = Path.Combine(Path.GetTempPath(), "am-nodepot-" + Guid.NewGuid().ToString("N"));
        var stateDir = Path.Combine(root, "Saved", "Orchestration");
        Directory.CreateDirectory(stateDir);
        try
        {
            var runs = 0;
            var report = DepotSync.Check(stateDir, (_, _, _, _) => { runs++; return new CommandResult(1, "no such file"); });

            Assert.Equal(0, runs);
            Assert.False(report.IsBehind);
            Assert.True(report.IsClear);
            Assert.Null(report.Error);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class FakeOrch
    {
        public List<string[]> Calls { get; } = [];

        public CommandResult Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout)
        {
            Calls.Add([command, .. arguments]);
            if (arguments.Contains("acquire"))
            {
                return new CommandResult(0, "GRANTED abc\nid=0123abcd-4567-89ab-cdef-0123456789ab  finish with: ...");
            }

            return new CommandResult(0, arguments.Contains("--relaunch-only") ? "editor up in 90 s" : "FINISHED abc");
        }
    }

    [Fact]
    public void JustLaunchOpensTheEditorUnderAnEditorGrantAndNeverSyncs()
    {
        var runner = new FakeOrch();

        var result = EditorLaunch.Run(STATE_DIR, 4242, 12345, runner.Run);

        Assert.True(result.IsUp);
        var acquire = runner.Calls[0];
        Assert.Equal("Editor", acquire[Array.IndexOf(acquire, "--kind") + 1]);
        Assert.DoesNotContain(runner.Calls, c => c.Any(a => a.EndsWith("sync.py", StringComparison.Ordinal)));
        Assert.Contains("--relaunch-only", runner.Calls[1]);
        Assert.Contains("finish", runner.Calls[^1]);
    }

    private static AgentSnapshot Master(bool alive = true, string surface = Delivery.CONSOLE_SURFACE, bool question = false)
    {
        return new AgentSnapshot
        {
            Key = "claude:master",
            Kind = AgentKind.Claude,
            SessionId = "master",
            Name = "MASTER AGENT",
            Surface = surface,
            Pid = 100,
            IsAlive = alive,
            PendingQuestion = question,
            HasPrompt = true,
            TranscriptPath = "master.jsonl",
            ResumeCommand = "claude --resume master",
        };
    }

    [Fact]
    public void SyncIsTypedIntoMasterAgentsConsoleSaysTheUserPressedIt()
    {
        var sync = SyncHandOff.Plan(Master(), hasInboxOwner: true, thenLaunch: false);
        var both = SyncHandOff.Plan(Master(), hasInboxOwner: true, thenLaunch: true);

        Assert.Equal(DeliveryRoute.Console, sync.Route);
        Assert.Null(sync.Note);
        Assert.Equal("[Agent Manager, the user pressed SYNC] sync with p4", sync.Text);
        Assert.Equal("[Agent Manager, the user pressed SYNC + LAUNCH] sync with p4, then launch the editor", both.Text);
    }

    [Fact]
    public void WithNoLiveMasterAgentNothingSyncsAndTheBarSaysSoInOneLine()
    {
        Assert.Equal(SyncHandOff.NO_MASTER_NOTE, SyncHandOff.Plan(null, hasInboxOwner: false, thenLaunch: false).Note);
        Assert.Equal(DeliveryRoute.Skip, SyncHandOff.Plan(Master(alive: false), hasInboxOwner: true, thenLaunch: true).Route);
        Assert.Equal(SyncHandOff.NO_MASTER_NOTE, SyncHandOff.Plan(Master(alive: false), hasInboxOwner: true, thenLaunch: true).Note);

        var asking = SyncHandOff.Plan(Master(question: true), hasInboxOwner: true, thenLaunch: false);
        Assert.Equal(DeliveryRoute.Skip, asking.Route);
        Assert.Equal(SyncHandOff.NOT_TAKEN_NOTE, asking.Note);

        Assert.Equal(DeliveryRoute.Inbox, SyncHandOff.Plan(Master(surface: "desktop"), hasInboxOwner: true, thenLaunch: false).Route);
    }

    private static OrchestratorView View(int[] editors, LaneEntry? lane = null, LaneEntry[]? queue = null)
    {
        return new OrchestratorView(STATE_DIR, DateTimeOffset.Now, true, false, "", "", null, lane, queue ?? [], 0, 0, 0, 0, editors);
    }

    [Fact]
    public void NobodyIsAskedToSyncWhileASyncIsQueuedRunningOrJustEnded()
    {
        var syncLane = new LaneEntry("agent:claude:1", "Master", "Sync", "why", START, 0, "syncing from p4");
        var editorLane = new LaneEntry("agent:claude:1", "Parser", "Editor", "why", START, 0, "using the editor");
        var running = DepotSync.ReadProgress(SyncJson("running"), _ => true, START);
        var ended = DepotSync.ReadProgress(SyncJson("succeeded"), _ => false, START)!;

        Assert.True(LaneProgressRules.IsSyncGoingOn(syncLane, [], null, START));
        Assert.True(LaneProgressRules.IsSyncGoingOn(editorLane, [syncLane with { Position = 1 }], null, START));
        Assert.True(LaneProgressRules.IsSyncGoingOn(null, [], running, START));
        Assert.True(LaneProgressRules.IsSyncGoingOn(null, [], ended, ended.EndedAt!.Value.AddMinutes(5)));
        Assert.False(LaneProgressRules.IsSyncGoingOn(null, [], ended, ended.EndedAt!.Value + LaneProgressRules.SYNC_QUIET_FOR));
        Assert.False(LaneProgressRules.IsSyncGoingOn(editorLane, [], null, START));
    }

    [Fact]
    public async Task ASyncSomeoneElseIsDoingKeepsTheReminderAwayAndTakesItDown()
    {
        var checks = 0;
        var syncQueued = new LaneEntry("agent:claude:9", "Master", "Sync", "why", DateTimeOffset.Now, 1, "queued");
        var watch = new LaneWatch(_ => { checks++; return Behind(56); }, mayCheckDepot: true);
        watch.Observe([View([], queue: [syncQueued])], DateTimeOffset.Now, false);
        watch.Observe([View([4020], queue: [syncQueued])], DateTimeOffset.Now, false);
        Assert.True(watch.IsSyncRecent(STATE_DIR, DateTimeOffset.Now));

        var asked = new LaneWatch(_ => Behind(56), mayCheckDepot: true);
        asked.Observe([View([])], DateTimeOffset.Now, false);
        asked.Observe([View([4020])], DateTimeOffset.Now, false);
        Assert.NotNull(await ReminderAfter(asked));
        asked.Observe([View([4020], queue: [syncQueued])], DateTimeOffset.Now, false);

        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(0, checks);
        Assert.Null(watch.Reminder);
        Assert.Null(asked.Reminder);
    }

    private static BehindReport Behind(int files) => new(2343, 2367, files, 1, 2, 3, [], null);

    private static async Task<SyncReminder?> ReminderAfter(LaneWatch watch)
    {
        for (var i = 0; i < 100 && watch.Reminder is null; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        return watch.Reminder;
    }

    [Fact]
    public async Task AnEditorAnAgentOpensWhileBehindRaisesTheReminder()
    {
        var checks = 0;
        var watch = new LaneWatch(_ => { checks++; return Behind(56); }, mayCheckDepot: true);
        var lane = new LaneEntry("agent:claude:1", "Parser pass 4", "Editor", "why", DateTimeOffset.Now, 0, "using the editor");

        watch.Observe([View([])], DateTimeOffset.Now, false);
        watch.Observe([View([4020], lane)], DateTimeOffset.Now, false);

        var reminder = await ReminderAfter(watch);
        Assert.NotNull(reminder);
        Assert.Equal("Parser pass 4", reminder.LaunchedBy);
        Assert.Equal(1, checks);

        watch.NoteSyncHandedOff(STATE_DIR, DateTimeOffset.Now);
        Assert.Null(watch.Reminder);
        Assert.True(watch.IsSyncRecent(STATE_DIR, DateTimeOffset.Now));
    }

    [Fact]
    public async Task NoReminderForAnEditorAlreadyOpenOneThatBlinkedTheManagersOwnLaunchAScratchRunOrNothingBehind()
    {
        var checks = 0;
        BehindReport Check(string _)
        {
            checks++;
            return Behind(56);
        }

        var atStart = new LaneWatch(Check, mayCheckDepot: true);
        atStart.Observe([View([4020])], DateTimeOffset.Now, false);

        var own = new LaneWatch(Check, mayCheckDepot: true);
        own.Observe([View([])], DateTimeOffset.Now, false);
        own.MarkOwnLaunch(DateTimeOffset.Now);
        own.Observe([View([4020])], DateTimeOffset.Now, false);

        var scratch = new LaneWatch(Check, mayCheckDepot: false);
        scratch.Observe([View([])], DateTimeOffset.Now, false);
        scratch.Observe([View([4020])], DateTimeOffset.Now, false);

        var blink = new LaneWatch(Check, mayCheckDepot: true);
        blink.Observe([View([4020])], DateTimeOffset.Now, false);
        blink.Observe([View([])], DateTimeOffset.Now, false);
        blink.Observe([View([4020])], DateTimeOffset.Now, false);

        var upToDate = new LaneWatch(_ => Behind(0), mayCheckDepot: true);
        upToDate.Observe([View([])], DateTimeOffset.Now, false);
        upToDate.Observe([View([4020])], DateTimeOffset.Now, false);

        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(0, checks);
        Assert.Null(atStart.Reminder);
        Assert.Null(own.Reminder);
        Assert.Null(scratch.Reminder);
        Assert.Null(blink.Reminder);
        Assert.Null(upToDate.Reminder);
    }
}
