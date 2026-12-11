using AgentManager.Core;
using AgentManager.Core.Chat;
using AgentManager.Core.Claude;
using AgentManager.Core.Codex;
using AgentManager.Core.Model;
using AgentManager.Core.Orchestration;
using AgentManager.Core.State;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

public sealed class StateClassifierTests
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static AgentSnapshot Agent(bool alive = true, bool working = true, bool prompted = true)
    {
        return new AgentSnapshot
        {
            Key = "claude:a",
            Kind = AgentKind.Claude,
            SessionId = "a",
            Name = "a",
            Surface = "CLI",
            IsAlive = alive,
            IsWorking = working,
            HasPrompt = prompted,
            LastEventAt = NOW,
            NeedsInputSince = NOW,
            TranscriptPath = "a.jsonl",
            ResumeCommand = "claude --resume a",
        };
    }

    private static LaneInfo Lane(string? queued = null, bool paused = false)
    {
        return new LaneInfo("claude:1:1", false, null, null, null, queued, 1, NOW, paused, 0, 0, 0, null, null);
    }

    [Fact]
    public void ClosedWindowIsClosed()
    {
        Assert.Equal(AgentState.Closed, StateClassifier.Classify(Agent(alive: false), null).State);
    }

    [Fact]
    public void ATurnTheUsageLimitRefusedIsPausedAndSaysWhy()
    {
        var stopped = Agent(working: false) with { LimitStopAt = NOW, LimitNote = "stopped on the usage limit, which resets Sat 10:46" };

        var verdict = StateClassifier.Classify(stopped, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Contains("usage limit", verdict.Reason);
    }

    [Fact]
    public void AnOpenDialogStillBeatsAUsageLimitStop()
    {
        var asking = Agent(working: false) with { LimitNote = "stopped on the usage limit", WaitingFor = "permission" };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, null).State);
    }

    [Fact]
    public void AStopWithNoNoteReadsAsBefore()
    {
        var stopped = Agent(working: false) with { LimitStopAt = NOW, LastTextAt = NOW };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(stopped, null).State);
    }

    [Fact]
    public void TurnEndedWithoutAQuestionIsFinished()
    {
        var finished = Agent(working: false) with { LastTextAt = NOW };

        var verdict = StateClassifier.Classify(finished, null);
        Assert.Equal((AgentState.Finished, false), (verdict.State, verdict.IsRead));
        Assert.Equal(AgentState.Finished, StateClassifier.Classify(finished, NOW.AddSeconds(1)).State);
    }

    [Fact]
    public void TurnEndedOnAQuestionNeedsInputUntilRead()
    {
        var asking = Agent(working: false) with { LastTextAt = NOW, AsksQuestion = true, QuestionAt = NOW, QuestionText = "Ship it?" };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, null).State);
        var read = StateClassifier.Classify(asking, NOW.AddSeconds(1));
        Assert.Equal((AgentState.Idle, true), (read.State, read.IsRead));
        Assert.Equal("turn ended on a question: Ship it?, marked read", read.Reason);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, NOW.AddSeconds(-1)).State);
    }

    [Fact]
    public void TaskBlockedOnTheUserNeedsInputUntilRead()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, Lane = Lane() with { TaskTitle = "Posing pages", TaskBlockedOnUser = true } };

        var verdict = StateClassifier.Classify(waiting, null);
        Assert.Equal(AgentState.NeedsInput, verdict.State);
        Assert.Equal("its task is blocked on you: Posing pages", verdict.Reason);
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(waiting, NOW.AddSeconds(1)).State);
    }

    [Fact]
    public void TaskBlockedOnTheUserIsNotRedWhileTheAgentQueuesForTheEditor()
    {
        var queued = Agent(working: false) with { RunningCommands = 1, LastTextAt = NOW, Lane = Lane() with { TaskTitle = "Search bar", TaskBlockedOnUser = true, QueuedKind = "Editor", QueuePosition = 1 } };

        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(queued, null).State);
    }

    [Fact]
    public void TaskBlockedOnTheUserIsNotRedWhileTheAgentWorks()
    {
        var working = Agent() with { Lane = Lane() with { TaskBlockedOnUser = true } };

        Assert.Equal(AgentState.Working, StateClassifier.Classify(working, null).State);
    }

    [Fact]
    public void WaitingOnTheUserIsRedEvenWithSomethingRunningInTheBackground()
    {
        var turnEnded = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 1 };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(turnEnded with { Lane = Lane() with { TaskBlockedOnUser = true } }, null).State);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(turnEnded with { AsksQuestion = true, QuestionAt = NOW, QuestionText = "Ship it?" }, null).State);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(turnEnded with { LastText = "Your call:" }, null).State);
    }

    [Fact]
    public void ARequestWithNoQuestionMarkWaitsOnTheUserUntilRead()
    {
        var asking = Agent(working: false) with { LastTextAt = NOW, LastPromptAt = NOW.AddMinutes(-1), LastText = "It's built.\n\nRefresh the page and pick one." };

        var verdict = StateClassifier.Classify(asking, null);
        Assert.Equal(AgentState.NeedsInput, verdict.State);
        Assert.Equal("waiting on you: Refresh the page and pick one.", verdict.Reason);
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(asking, NOW.AddSeconds(1)).State);
    }

    [Fact]
    public void ARequestOnlyCountsOnceItsTurnHasEnded()
    {
        var working = Agent() with { LastTextAt = NOW, LastText = "Refresh the page." };

        Assert.Equal(AgentState.Working, StateClassifier.Classify(working, null).State);
    }

    [Fact]
    public void ARequestFromBeforeTheLastPromptHasBeenAnswered()
    {
        var answered = Agent(working: false) with { LastTextAt = NOW.AddMinutes(-5), LastPromptAt = NOW.AddMinutes(-1), LastText = "Your call:" };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(answered, null).State);
    }

    [Theory]
    [InlineData("Say \"cut over\" when you're ready.")]
    [InlineData("Nothing gets built until you say go.")]
    [InlineData("Still waiting on you:")]
    [InlineData("Pick one or a few bases per sound, then tell me.")]
    [InlineData("Refresh the page, then switch reports with the dropdown at the top.")]
    [InlineData("I still need to know where report (2).csv came from.")]
    [InlineData("The brief is on a new channel, but nothing reaches Astra until you run this in its window:")]
    [InlineData("Your call:")]
    [InlineData("## Your call")]
    [InlineData("Save your picks when you're done and tell me \"use my picks\".")]
    [InlineData("I'm also waiting on your yes or no about the restarted agents.")]
    [InlineData("The editor is free for you to play it.")]
    [InlineData("The task is parked, blocked on you, with these steps recorded.")]
    [InlineData("Everything is still unsubmitted and waiting for you to play it.")]
    [InlineData("Ready to pose:")]
    [InlineData("**The preview is ready at http://127.0.0.1:8766.**")]
    [InlineData("Neither file has been touched, so it still needs you to run this in its window:")]
    [InlineData("Once you've chosen a base, I'll offer layers one at a time.")]
    [InlineData("This changes the design, so I want your yes before building.")]
    [InlineData("Want me to apply the same fix to the importer? It would bring its run time to about 950 ms and smooth out the retries.")]
    [InlineData("Or do you want to profile more first? Lines 20-22 in the importer are still the main block, and only the schema can change those.")]
    [InlineData("Should I do the cache next? I'd do it first, because it blocks repeated queries after a miss.")]
    [InlineData("I can't rename this window from inside my turn, so please type these here:\n```\n/rename Master Agent\n```")]
    [InlineData("Which one, A or B? I'll start as soon as you've picked and you're done testing.")]
    [InlineData("Should I raise the full timeout too? One. Two. Three. Four. Five.")]
    [InlineData("Keep that, or do you want a different rule? One. Two. Three. Four. Five. Six. Seven. Eight. Nine.")]
    [InlineData("A (low limit), B (middle limit) or C (high limit)?")]
    [InlineData("Which do you want?\n\n- **A**: fast\n- **B**: slow\n- **C**: both")]
    [InlineData("If you haven't yet, run this in Astra's window:")]
    [InlineData("If you change anything, press Ctrl+S and tell me.")]
    [InlineData("Test it in PIE.")]
    [InlineData("Run the game and check the menu.")]
    [InlineData("Waiting on you.")]
    [InlineData("You need to run the packager.")]
    [InlineData("Say go.")]
    [InlineData("Log in to the server, then I can push.")]
    [InlineData("the four new icons skipped your design review, so they stay out unless you approve them.")]
    [InlineData("Once login works again, tell me to push and I'll do the final checks and submit.")]
    [InlineData("Once that build finishes and the editor reopens, you can test straight away, and I'll be here.")]
    public void MessagesThatLeftTheNextStepToTheUser(string message)
    {
        Assert.NotNull(AgentManager.Core.Transcripts.Questions.FindRequest(message));
    }

    [Theory]
    [InlineData("You don't need to do anything.")]
    [InlineData("Refresh the page. You don't need to do anything else, and you don't need to do anything today.")]
    [InlineData("I'll tell you as each one finishes.")]
    [InlineData("If the menu clips the text, tell me and I'll widen it.")]
    [InlineData("Tell me if you'd rather leave them alone.")]
    [InlineData("Let me know if you want it changed.")]
    [InlineData("Still waiting on the C++/tools reviewer; its findings also tell me what changed inside the four edited data assets.")]
    [InlineData("A few skill history lines still say \"commit 4f2a9c0, unpushed\"; they'll be corrected.")]
    [InlineData("The rising one is for agents that need you.")]
    [InlineData("Windows only allows sound once you've clicked or pressed a key in the window.")]
    [InlineData("That button is supposed to be hidden in guest mode until you have the admin role.")]
    [InlineData("Click & Connect not working](https://example.org/x)")]
    [InlineData("Your turn is now held back whenever the dragged window is off the middle of your screen.")]
    [InlineData("When Astra posts a candidate I'll publish it to the same page for your yes.")]
    [InlineData("Any finished card whose task is blocked on you goes red.")]
    [InlineData("The skill docs that were waiting on your server login are updated too.")]
    [InlineData("The build and re-measure are still running. I'll report back when the numbers are in.")]
    [InlineData("I'm waiting in the queue and will carry on automatically when the lane frees up.")]
    [InlineData("Pushed as commit 4f2a9c1.\n\n| Press | Open |\n|---|---|\n| a | b |")]
    [InlineData("It's in.\n\n```\nrun this\n```")]
    [InlineData("The page is http://127.0.0.1:8766/?report=daily and it is built.")]
    [InlineData("Why did it stall? The waiter matched a word. It's fixed. The test passes. The hold is gone. Nothing else changed.")]
    [InlineData("Did I break the parser? No. It uses another module. It runs. It is built. It is tested.")]
    [InlineData("A soft pair plays, and the icon is a bobbing yellow ?")]
    [InlineData("I'm not holding the build slot; nothing is waiting on you, and nothing is submitted.")]
    [InlineData("I'm putting them straight in the game so you can test, rather than waiting for your approval first, and nothing is submitted.")]
    [InlineData("If you want it changed, tell me.")]
    [InlineData("It isn't finished. Next:\n- Run the API suite at 30 and 60 ms, and read the numbers.")]
    public void MessagesThatDidNot(string message)
    {
        Assert.Null(AgentManager.Core.Transcripts.Questions.FindRequest(message));
    }

    [Fact]
    public void QuestionWorkedPastEarlierInTheTurnStillFinishes()
    {
        var agent = Agent(working: false) with { LastTextAt = NOW, AsksQuestion = true, QuestionAt = NOW.AddMinutes(-3) };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(agent, null).State);
    }

    private static BridgeInfo Bridge(params BridgePeer[] peers)
    {
        return new BridgeInfo("search-bar", peers, 1, NOW, "a", false);
    }

    [Fact]
    public void BriefNobodyHasJoinedDoesNotWaitOnTheUser()
    {
        var posted = Agent(working: false) with { LastTextAt = NOW, Bridges = [Bridge()] };

        var verdict = StateClassifier.Classify(posted, null);
        Assert.Equal(AgentState.Finished, verdict.State);
        Assert.Equal("turn ended, nothing asked", verdict.Reason);
    }

    private const string HANDED_TO_ASTRA = "The bridge to Astra is open. Astra has read the brief and owns the work from here. It will build a few versions of the swing-around and show them on a review page, and nothing goes into the game until you pick one.";

    [Fact]
    public void HandOffToAWorkingPartnerWaitsOnThePartnerNotTheUser()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", IsWorking: true);
        var handed = Agent(working: false) with { LastTextAt = NOW, LastText = HANDED_TO_ASTRA, Bridges = [Bridge(astra)] };

        var verdict = StateClassifier.Classify(handed, null);
        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on Astra (search-bar)", verdict.Reason);
    }

    [Fact]
    public void HandOffWaitsOnTheUserOnceThePartnerStops()
    {
        var astra = new BridgePeer("Astra", true, "codex:t");
        var handed = Agent(working: false) with { LastTextAt = NOW, LastText = HANDED_TO_ASTRA, Bridges = [Bridge(astra)] };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(handed, null).State);
    }

    [Fact]
    public void AQuestionStaysRedWhileThePartnerWorks()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", IsWorking: true);
        var asking = Agent(working: false) with { LastTextAt = NOW, LastText = "Ship it?", AsksQuestion = true, QuestionAt = NOW, QuestionText = "Ship it?", Bridges = [Bridge(astra)] };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, null).State);
    }

    [Fact]
    public void AWorkingPartnerKeepsAQuietBridgeOnTheCard()
    {
        var working = new BridgeInfo("search-bar", [new BridgePeer("Astra", true, "codex:t", IsWorking: true)], 1, NOW.AddHours(-3), "a", false);
        var idle = working with { Peers = [new BridgePeer("Astra", true, "codex:t")] };

        Assert.True(AgentManager.Core.Transcripts.BridgeRules.IsLive(working, null, NOW));
        Assert.False(AgentManager.Core.Transcripts.BridgeRules.IsLive(idle, null, NOW));
    }

    [Fact]
    public void BriefAnotherAgentJoinedIsNotWaitingOnTheUser()
    {
        var astra = new BridgePeer("Astra", true);
        var joined = Agent(working: false) with { LastTextAt = NOW, Bridges = [Bridge(astra)] };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(joined, null).State);
    }

    [Fact]
    public void WaitingOnAJoinedBridgeInTheBackgroundIsNotFinished()
    {
        var astra = new BridgePeer("Astra", true);
        var bridge = new BridgeInfo("search-bar", [astra], 2, NOW, "Astra", true);
        var waiting = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 1, ListeningOn = "search-bar", Bridges = [bridge] };

        var verdict = StateClassifier.Classify(waiting, null);
        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on Astra (search-bar)", verdict.Reason);

        Assert.Equal(AgentState.Working, StateClassifier.Classify(waiting with { RunningCommands = 2 }, null).State);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(waiting with { IsWorking = true }, null).State);
    }

    [Fact]
    public void AnyBackgroundCommandIsNotFinished()
    {
        var running = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 2 };

        var verdict = StateClassifier.Classify(running, null);
        Assert.Equal(AgentState.Working, verdict.State);
        Assert.Equal("2 background commands running", verdict.Reason);
    }

    [Fact]
    public void AServerLeftUpWaitsOnTheUserUntilRead()
    {
        var serving = Agent(working: false) with { LastTextAt = NOW, RunningServers = 1 };

        var verdict = StateClassifier.Classify(serving, null);
        Assert.Equal(AgentState.NeedsInput, verdict.State);
        Assert.Equal("it left a local server up for you to look at", verdict.Reason);
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(serving, NOW.AddSeconds(1)).State);
    }

    [Fact]
    public void AServerDoesNotHideWorkStillRunning()
    {
        var inTurn = Agent() with { RunningServers = 1 };
        var withAJob = Agent(working: false) with { LastTextAt = NOW, RunningServers = 1, RunningCommands = 1 };

        Assert.Equal(AgentState.Working, StateClassifier.Classify(inTurn, null).State);
        Assert.Equal("1 background commands running", StateClassifier.Classify(withAJob, null).Reason);
    }

    [Fact]
    public void BriefNobodyJoinedWithAListenerRunningIsStillWork()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 1, Bridges = [Bridge()] };

        Assert.Equal(AgentState.Working, StateClassifier.Classify(waiting, null).State);
    }

    [Fact]
    public void BlockingPromptAfterTheTurnIsNeverFinished()
    {
        var agent = Agent(working: false) with { LastTextAt = NOW, WaitingFor = "permission" };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void NeverPromptedSessionIsIdle()
    {
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(Agent(working: false, prompted: false), null).State);
    }

    [Fact]
    public void BlockingPromptBeatsTheLane()
    {
        var agent = Agent() with { WaitingFor = "permission", Lane = Lane(queued: "PIE") };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void QueuedOrPausedOnTheLaneIsOrange()
    {
        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(Agent() with { Lane = Lane(queued: "Build") }, null).State);
        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(Agent() with { Lane = Lane(paused: true) }, null).State);
    }

    private static LaneInfo Holder(string kind = "PIE", bool paused = false)
    {
        return new LaneInfo("claude:1:1", true, kind, "door fix", NOW, null, 0, null, paused, 0, 0, 0, null, null);
    }

    private static ToolCall EditorCall()
    {
        return new ToolCall("t", "mcp__unreal-mcp__call_tool", "spawn a door", Activity.Tools, NOW, null, false, true);
    }

    [Theory]
    [InlineData("PIE")]
    [InlineData("Editor")]
    [InlineData("Build")]
    [InlineData("Sync")]
    public void HoldingTheEditorLaneIsPurple(string kind)
    {
        var verdict = StateClassifier.Classify(Agent() with { Lane = Holder(kind) }, null);

        Assert.Equal(AgentState.UsingEditor, verdict.State);
        Assert.Equal($"holds the editor lane ({kind}): door fix", verdict.Reason);
    }

    [Fact]
    public void AGrantOutsideTheEditorLaneStaysGreen()
    {
        var deploy = new LaneInfo("claude:1:1", false, "Deploy", "ship it", NOW, null, 0, null, false, 0, 0, 0, null, null);

        Assert.Equal(AgentState.Working, StateClassifier.Classify(Agent() with { Lane = deploy }, null).State);
    }

    [Fact]
    public void HoldingTheEditorLaneAfterTheTurnIsNotFinished()
    {
        var agent = Agent(working: false) with { LastTextAt = NOW, Lane = Holder() };

        Assert.Equal(AgentState.UsingEditor, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void BlockingPromptBeatsTheEditor()
    {
        var agent = Agent() with { WaitingFor = "permission", Lane = Holder() };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void QuestionAtTheEndOfTheTurnIsRedThenPurpleOnceRead()
    {
        var agent = Agent(working: false) with { LastTextAt = NOW, AsksQuestion = true, QuestionAt = NOW, QuestionText = "Ship it?", Lane = Holder() };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
        Assert.Equal(AgentState.UsingEditor, StateClassifier.Classify(agent, NOW.AddSeconds(1)).State);
    }

    [Fact]
    public void QuestionWhileHoldingTheEditorStaysPurple()
    {
        var agent = Agent() with { AsksQuestion = true, QuestionAt = NOW, Lane = Holder() };

        Assert.Equal(AgentState.UsingEditor, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void PausedByTheUsersHoldIsOrangeWhileHoldingTheLane()
    {
        var agent = Agent() with { Lane = Holder(paused: true) };

        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void CallingTheEditorWithNoGrantIsPurple()
    {
        var verdict = StateClassifier.Classify(Agent() with { CurrentTool = EditorCall() }, null);

        Assert.Equal(AgentState.UsingEditor, verdict.State);
        Assert.Equal("calling the editor: spawn a door", verdict.Reason);
    }

    [Fact]
    public void QueuedForTheLaneStaysOrangeWhileItsCommandWaits()
    {
        var agent = Agent() with { CurrentTool = EditorCall(), Lane = Lane(queued: "Editor") };

        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void OwnerWithASessionIdLinksByTheSession()
    {
        var bySession = new Dictionary<string, string> { ["s1"] = "claude:s1" };
        var byPid = new Dictionary<int, string> { [7] = "claude:other" };

        Assert.Equal("claude:s1", AgentHub.ClaudeAgentOf("s1", 7, true, bySession, byPid));
    }

    [Fact]
    public void LiveOwnerWithNoSessionIdLinksByItsPid()
    {
        var byPid = new Dictionary<int, string> { [7] = "claude:home" };

        Assert.Equal("claude:home", AgentHub.ClaudeAgentOf("", 7, true, new Dictionary<string, string>(), byPid));
        Assert.Null(AgentHub.ClaudeAgentOf("", 8, true, new Dictionary<string, string>(), byPid));
    }

    [Fact]
    public void DeadOwnerWithNoSessionIdNeverTakesAReusedPid()
    {
        var byPid = new Dictionary<int, string> { [7] = "claude:home" };

        Assert.Null(AgentHub.ClaudeAgentOf("", 7, false, new Dictionary<string, string>(), byPid));
    }

    [Fact]
    public void QuestionWhileWorkingIsYellowUntilRead()
    {
        var asking = Agent() with { AsksQuestion = true, QuestionAt = NOW };

        Assert.Equal(AgentState.Asked, StateClassifier.Classify(asking, null).State);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(asking, NOW.AddSeconds(1)).State);
    }

    private static LaneInfo OpenTask(string? blockedOn = null, DateTimeOffset? updated = null, bool onUser = false, string? why = null, string? next = null)
    {
        return Lane() with { TaskTitle = "Build the assets", TaskBlockedOn = blockedOn, TaskWhy = why, TaskNext = next, TaskBlockedOnUser = onUser, TaskUpdatedAt = updated ?? NOW };
    }

    private static PromptLine[] PromptsAt(params int[] minutesAgo)
    {
        return minutesAgo.Select((m, i) => new PromptLine(NOW.AddMinutes(-m), "go", i + 1)).ToArray();
    }

    [Fact]
    public void ATurnThatEndedWithItsTaskBlockedOnAnotherAgentIsPausedAndSaysOnWhat()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, Lane = OpenTask(blockedOn: "parser-fix", why: "its decision on the tap") };

        var verdict = StateClassifier.Classify(waiting, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on parser-fix: its decision on the tap", verdict.Reason);
    }

    [Fact]
    public void ATurnThatEndedWithItsTaskStillInProgressIsPausedAndSaysWhatIsNext()
    {
        var open = Agent(working: false) with { LastTextAt = NOW, Lane = OpenTask(next: "build the assets") };

        var verdict = StateClassifier.Classify(open, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("task still open, next: build the assets", verdict.Reason);
    }

    [Fact]
    public void ATaskWaitingOnTheUsersTestIsTurquoiseUntilRead()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, Lane = OpenTask(blockedOn: LaneInfo.USER_TEST, why: "try the app in PIE and watch the retry") };

        var verdict = StateClassifier.Classify(waiting, null);
        Assert.Equal(AgentState.AwaitingTest, verdict.State);
        Assert.Equal("waiting on you to test: try the app in PIE and watch the retry", verdict.Reason);
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(waiting, NOW.AddSeconds(1)).State);
        Assert.Equal("waiting on you to test: Build the assets", StateClassifier.Classify(waiting with { Lane = OpenTask(blockedOn: LaneInfo.USER_TEST) }, null).Reason);
    }

    [Fact]
    public void ATaskWaitingOnTheUsersTestBeatsTheWordsOfItsLastMessage()
    {
        var asking = Agent(working: false) with { LastTextAt = NOW, LastText = "Your call: try it in PIE and tell me how it feels.", AsksQuestion = true, QuestionAt = NOW, QuestionText = "Does it feel right?" };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, null).State);
        Assert.Equal(AgentState.AwaitingTest, StateClassifier.Classify(asking with { Lane = OpenTask(blockedOn: LaneInfo.USER_TEST) }, null).State);
    }

    [Fact]
    public void ATaskWaitingOnTheUsersTestIsNotTurquoiseWhileAPromptBlocksOrTheAgentWorksOrQueues()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, Lane = OpenTask(blockedOn: LaneInfo.USER_TEST) };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(waiting with { PendingQuestion = true, QuestionText = "Allow the edit?" }, null).State);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(waiting with { IsWorking = true }, null).State);
        var queued = waiting with { RunningCommands = 1, Lane = waiting.Lane! with { QueuedKind = "PIE", QueuePosition = 1 } };
        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(queued, null).State);
        Assert.Equal(AgentState.AwaitingTest, StateClassifier.Classify(waiting with { RunningCommands = 1 }, null).State);
    }

    [Fact]
    public void ATaskBlockedOnTheUserThatTheUserHasSinceAnsweredIsNotRed()
    {
        var answered = Agent(working: false) with
        {
            LastTextAt = NOW,
            Prompts = PromptsAt(2),
            Lane = OpenTask(blockedOn: "user", onUser: true, updated: NOW.AddMinutes(-10), why: "Page v5: the user finishes those holds"),
        };

        var verdict = StateClassifier.Classify(answered, null);
        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("its task still says it waits on you, but you answered since: Page v5: the user finishes those holds", verdict.Reason);

        Assert.Equal(AgentState.Working, StateClassifier.Classify(answered with { Subagents = [new SubagentInfo("s", "Plan", "plan", true, NOW, 0)] }, null).State);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(answered with { Lane = answered.Lane! with { TaskUpdatedAt = NOW } }, null).State);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(answered with { Prompts = [] }, null).State);
    }

    [Fact]
    public void ATaskBlockedOnTheUserStaysRedNotPaused()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, Lane = OpenTask(blockedOn: "user", onUser: true) };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(waiting, null).State);
    }

    [Fact]
    public void AnOpenTaskIsNotPausedWhileTheAgentWorks()
    {
        Assert.Equal(AgentState.Working, StateClassifier.Classify(Agent() with { Lane = OpenTask() }, null).State);
    }

    [Fact]
    public void ATurnThatEndedWithNoTaskIsStillFinished()
    {
        var done = Agent(working: false) with { LastTextAt = NOW, Lane = Lane() };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(done, null).State);
    }

    [Fact]
    public void ATaskLastTouchedInAMuchEarlierTurnDoesNotPauseACard()
    {
        var stale = Agent(working: false) with { LastTextAt = NOW, Prompts = PromptsAt(90, 60, 30, 10), Lane = OpenTask(updated: NOW.AddMinutes(-70)) };

        Assert.Equal(AgentState.Finished, StateClassifier.Classify(stale, null).State);
    }

    [Fact]
    public void ATaskTouchedInTheLastTurnOrTheOneBeforeItCounts()
    {
        var thisTurn = Agent(working: false) with { LastTextAt = NOW, Prompts = PromptsAt(90, 60, 30, 10), Lane = OpenTask(updated: NOW.AddMinutes(-5)) };
        var turnBefore = thisTurn with { Lane = OpenTask(updated: NOW.AddMinutes(-20)) };

        Assert.Equal(AgentState.Paused, StateClassifier.Classify(thisTurn, null).State);
        Assert.Equal(AgentState.Paused, StateClassifier.Classify(turnBefore, null).State);
    }

    [Fact]
    public void AnOldTaskOnASessionWithOnlyOneTurnStillCountsHoweverOld()
    {
        var waitingLong = Agent(working: false) with { LastTextAt = NOW, Prompts = PromptsAt(600), Lane = OpenTask(blockedOn: "x", updated: NOW.AddHours(-9)) };

        Assert.Equal(AgentState.Paused, StateClassifier.Classify(waitingLong, null).State);
    }

    [Fact]
    public void HoldingTheLaneBeatsPaused()
    {
        var holding = Agent(working: false) with { LastTextAt = NOW, Lane = Holder() with { TaskTitle = "Build the assets", TaskUpdatedAt = NOW } };

        Assert.Equal(AgentState.UsingEditor, StateClassifier.Classify(holding, null).State);
    }

    [Fact]
    public void RunningSubagentKeepsAFinishedTurnWorking()
    {
        var agent = Agent(working: false) with { Subagents = [new SubagentInfo("s", "Explore", "x", true, NOW, 0)] };

        Assert.Equal(AgentState.Working, StateClassifier.Classify(agent, null).State);
    }

    private static BridgeInfo CacheBridge(BridgePeer peer, bool isListening = false)
    {
        return new BridgeInfo("cache-layer", [peer], 3, NOW, "a", isListening);
    }

    [Fact]
    public void AWaitDeclaredOnAnotherAgentThisTurnDecidesOverItsWords()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", Owner: "agent:astra-cache-layer");
        var declared = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastPromptAt = NOW.AddMinutes(-10),
            LastText = "Your call: pick a pose once Astra posts them.",
            AsksQuestion = true,
            QuestionAt = NOW,
            QuestionText = "Shorts or trousers?",
            Bridges = [CacheBridge(astra)],
            Lane = OpenTask(blockedOn: "agent:astra-cache-layer", why: "round 5 renders", updated: NOW.AddMinutes(-1)),
        };

        var verdict = StateClassifier.Classify(declared, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on Astra (cache-layer): round 5 renders", verdict.Reason);
    }

    [Fact]
    public void AWaitOnAnotherAgentEndsWhenItsReplyWakesTheAgent()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", Owner: "agent:astra-cache-layer");
        var woken = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastPromptAt = NOW.AddMinutes(-30),
            TurnStartedAt = NOW.AddMinutes(-2),
            AsksQuestion = true,
            QuestionAt = NOW,
            QuestionText = "Which one, A or B?",
            Bridges = [CacheBridge(astra)],
            Lane = OpenTask(blockedOn: "agent:astra-cache-layer", why: "round 5", updated: NOW.AddMinutes(-10)),
        };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(woken, null).State);
        Assert.Equal(AgentState.Paused, StateClassifier.Classify(woken with { TurnStartedAt = NOW.AddMinutes(-20) }, null).State);
    }

    [Fact]
    public void AWaitOnItsWorkersEndsWhenTheyFinishAndWakeIt()
    {
        var woken = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastText = "All three workers are back. Which build do you want first, A or B?",
            AsksQuestion = true,
            QuestionAt = NOW,
            QuestionText = "Which build do you want first, A or B?",
            LastPromptAt = NOW.AddMinutes(-60),
            TurnStartedAt = NOW.AddMinutes(-1),
            Lane = OpenTask(blockedOn: "agents", why: "3 background workers", updated: NOW.AddMinutes(-50)),
        };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(woken, null).State);
    }

    [Fact]
    public void AWaitDeclaredOnAnotherAgentInAnEarlierTurnGivesWayToANewRequest()
    {
        var earlier = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastPromptAt = NOW.AddMinutes(-5),
            LastText = "Refresh the page and pick one.",
            Lane = OpenTask(blockedOn: "agent:astra-x", updated: NOW.AddMinutes(-20)),
        };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(earlier, null).State);
        Assert.Equal(AgentState.Paused, StateClassifier.Classify(earlier with { LastText = "It's built." }, null).State);
    }

    [Fact]
    public void AWaitDeclaredOnItsBackgroundWorkIsGreenWhileThatWorkRunsAndPausedAfter()
    {
        var running = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastText = "Then I'll give you what you need to try in game.",
            Subagents = [new SubagentInfo("s", "general", "boss", true, NOW, 0)],
            Lane = OpenTask(blockedOn: StateClassifier.ON_BACKGROUND, why: "three workers"),
        };

        Assert.Equal((AgentState.Working, "1 subagents running"), (StateClassifier.Classify(running, null).State, StateClassifier.Classify(running, null).Reason));
        var done = running with { Subagents = [] };
        Assert.Equal("waiting on its background work: three workers", StateClassifier.Classify(done, null).Reason);
    }

    [Fact]
    public void AWaitOnTheUserAnsweredInAQuestionDialogIsNotRed()
    {
        var answered = Agent(working: false) with
        {
            LastTextAt = NOW,
            AnsweredAt = NOW.AddMinutes(-1),
            Lane = OpenTask(blockedOn: "user", onUser: true, updated: NOW.AddMinutes(-8), why: "approve round 4"),
        };

        var verdict = StateClassifier.Classify(answered, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("its task still says it waits on you, but you answered since: approve round 4", verdict.Reason);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(answered with { AnsweredAt = NOW.AddMinutes(-9) }, null).State);
    }

    [Fact]
    public void APostFromThePartnerThatBriefedItAnswersItsDeclaredTestAndItsWords()
    {
        var partner = new BridgePeer("Cache rework", true, "claude:h", Owner: "claude:1:1");
        var bridge = CacheBridge(partner) with { UnreadForMeAt = NOW.AddMinutes(1), UnreadForMeFrom = "Cache rework", WorksForPartner = true };
        var astra = Agent(working: false) with
        {
            Kind = AgentKind.Codex,
            LastTextAt = NOW,
            LastText = "Your call: approve the look.",
            Bridges = [bridge],
            Lane = OpenTask(blockedOn: LaneInfo.USER_TEST, why: "round 4 approval", updated: NOW.AddSeconds(-10)),
        };

        var verdict = StateClassifier.Classify(astra, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("unread mail from Cache rework on cache-layer, posted 12:01", verdict.Reason);
        var olderPost = astra with { Bridges = [bridge with { UnreadForMeAt = NOW.AddMinutes(-1) }] };
        Assert.Equal(AgentState.AwaitingTest, StateClassifier.Classify(olderPost, null).State);
    }

    /// <summary>A real case, replayed on a scratch run: its own Astra posted its result after the Claude filed task test, and the card fell from turquoise to paused.</summary>
    [Fact]
    public void ItsOwnWorkersPostDoesNotAnswerTheUsersTest()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", Owner: "agent:astra-login-page");
        var bridge = new BridgeInfo("login-page", [astra], 4, NOW, "Astra", false, null, NOW.AddMinutes(1), "Astra: login-page");
        var claude = Agent(working: false) with { LastTextAt = NOW, Bridges = [bridge], Lane = OpenTask(blockedOn: LaneInfo.USER_TEST, why: "give yourself a ring and put it on", updated: NOW.AddSeconds(-10)) };

        Assert.Equal(AgentState.AwaitingTest, StateClassifier.Classify(claude, null).State);
        var onTheAstra = claude with { Lane = OpenTask(blockedOn: "agent:astra-login-page", why: "the login page", updated: NOW.AddSeconds(-10)) };
        Assert.Equal("unread mail from Astra: login-page on login-page, posted 12:01", StateClassifier.Classify(onTheAstra, null).Reason);
        var asking = claude with { Lane = null, AsksQuestion = true, QuestionAt = NOW, QuestionText = "Gold or silver?" };
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(asking, null).State);
    }

    [Fact]
    public void FinishedWithAPartnersPostUnreadIsNotFinished()
    {
        var partner = new BridgePeer("Cache rework", true, "claude:h", Owner: "claude:1:1");
        var astra = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastText = "Round 4 is done.",
            Bridges = [CacheBridge(partner) with { UnreadForMeAt = NOW.AddMinutes(-2), UnreadForMeFrom = "Cache rework" }],
        };

        var verdict = StateClassifier.Classify(astra, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("unread mail from Cache rework on cache-layer, posted 11:58", verdict.Reason);
    }

    [Fact]
    public void APartnerThatHasNotReadThePostHoldsTheJobAndTheCardSaysSo()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", Owner: "agent:astra-cache-layer", UnreadAt: NOW.AddMinutes(-1));
        var handed = Agent(working: false) with { LastTextAt = NOW, LastText = "The halves start once you approve the look.", Bridges = [CacheBridge(astra)] };

        var verdict = StateClassifier.Classify(handed, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on Astra (cache-layer), which has not read your post from 11:59", verdict.Reason);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(handed with { Bridges = [CacheBridge(astra with { UnreadAt = null })] }, null).State);
    }

    [Fact]
    public void WaitingOnAPartnerThatWaitsOnYouSaysSo()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", State: AgentState.NeedsInput);
        var waiting = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 1, ListeningOn = "cache-layer", Bridges = [CacheBridge(astra, isListening: true)] };

        Assert.Equal("waiting on Astra (cache-layer), which waits on you", StateClassifier.Classify(waiting, null).Reason);
    }

    [Fact]
    public void ClassifyAllGivesEachPartnerTheStateItsOwnCardGot()
    {
        var claude = Agent(working: false) with { Key = "claude:a", LastTextAt = NOW, RunningCommands = 1, ListeningOn = "cache-layer", Bridges = [CacheBridge(new BridgePeer("Astra", true, "codex:t"), isListening: true)] };
        var astra = Agent(working: false) with { Key = "codex:t", Kind = AgentKind.Codex, LastTextAt = NOW, PendingQuestion = true, QuestionText = "Which shorts?" };

        var verdicts = StateClassifier.ClassifyAll([claude, astra], _ => null);

        Assert.Equal(AgentState.NeedsInput, verdicts[1].Verdict.State);
        Assert.Equal("waiting on Astra (cache-layer), which waits on you", verdicts[0].Verdict.Reason);
        Assert.Equal(AgentState.NeedsInput, verdicts[0].Agent.Bridges[0].Peers[0].State);
    }

    [Fact]
    public void AMonitorAloneIsAWaitNotWorkAndNotFinished()
    {
        var watching = Agent(working: false) with { LastTextAt = NOW, LastText = "It's built.", RunningMonitors = 1, MonitorDetail = "the packager's upload" };

        var verdict = StateClassifier.Classify(watching, null);

        Assert.Equal(AgentState.Paused, verdict.State);
        Assert.Equal("waiting on its monitor: the packager's upload", verdict.Reason);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(watching with { LastText = "Your call:" }, null).State);
    }

    [Fact]
    public void AListenerOnItsOwnInboxIsAWait()
    {
        var waiting = Agent(working: false) with { LastTextAt = NOW, RunningCommands = 1, ListeningOn = "work-x" };

        Assert.Equal((AgentState.Paused, "waiting on mail on work-x"), (StateClassifier.Classify(waiting, null).State, StateClassifier.Classify(waiting, null).Reason));
        Assert.Equal("waiting on its inbox", StateClassifier.Classify(waiting with { ListeningOn = "*" }, null).Reason);
    }

    [Fact]
    public void AForegroundWaitOnABridgeIsAWaitOnThePartner()
    {
        var astra = new BridgePeer("Astra", true, "codex:t", IsWorking: true);
        var waiting = Agent() with { IsWaitingOnBridge = true, ListeningOn = "cache-layer", Bridges = [CacheBridge(astra, isListening: true)] };

        var verdict = StateClassifier.Classify(waiting, null);

        Assert.Equal((AgentState.Paused, "waiting on Astra (cache-layer)"), (verdict.State, verdict.Reason));
        Assert.Equal(AgentState.Working, StateClassifier.Classify(waiting with { IsWaitingOnBridge = false }, null).State);
    }

    [Fact]
    public void AQueuedAgentIsOrangeWhateverItsWordsAsk()
    {
        var queued = Agent(working: false) with { LastTextAt = NOW, LastText = "Your call:", AsksQuestion = true, QuestionAt = NOW, QuestionText = "Ship it?", RunningCommands = 1, Lane = Lane(queued: "Build") };

        Assert.Equal(AgentState.LaneBlocked, StateClassifier.Classify(queued, null).State);
    }

    /// <summary>A request with only background work running is a real wait on the user.</summary>
    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public void ARequestWithOnlyItsOwnBackgroundWorkRunningStillWaitsOnTheUser(int commands, int subagents, int monitors)
    {
        var agent = Agent(working: false) with
        {
            LastTextAt = NOW,
            LastText = "Say \"push\" and I'll submit it.",
            RunningCommands = commands,
            RunningMonitors = monitors,
            Subagents = subagents == 0 ? [] : [new SubagentInfo("s", "Plan", "plan", true, NOW, 0)],
        };

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }
}

public sealed class ChatLogTests
{
    private static readonly DateTimeOffset AT = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReceiverRecordsOfOneBroadcastBecomeOneMessageToTheChannel()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Orchestrator, "A", "B", "k:a", "k:b", "parser", null, "text"), false);
        log.Add(new ChatMessage("2", AT.AddSeconds(1), ChatChannel.Orchestrator, "A", "C", "k:a", "k:c", "parser", null, "text"), false);

        var message = Assert.Single(log.Snapshot());
        Assert.Equal("#parser", message.To);
    }

    [Fact]
    public void OneTextSentToSeveralAgentsNamesThemAll()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Peer, "M", "B", "k:m", null, null, null, "release the lane"), true);
        log.Add(new ChatMessage("2", AT.AddSeconds(1), ChatChannel.Peer, "M", "C", "k:m", null, null, null, "release the lane"), true);
        log.Add(new ChatMessage("3", AT.AddSeconds(2), ChatChannel.Peer, "M", "B", "k:m", "k:b", null, null, "release the lane"), false);

        var message = Assert.Single(log.Snapshot());
        Assert.Equal("B, C", message.To);
        Assert.Equal(2, message.Recipients);
    }

    [Fact]
    public void TwoAgentsSayingTheSameThingAreTwoMessages()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Peer, "A", "M", "k:a", "k:m", null, null, "Done."), true);
        log.Add(new ChatMessage("2", AT.AddSeconds(5), ChatChannel.Peer, "B", "M", "k:b", "k:m", null, null, "Done."), true);

        var messages = log.Snapshot();
        Assert.Equal(["A", "B"], messages.Select(m => m.From));
    }

    [Fact]
    public void AReceiverThatCannotTellWhoSentAMessageStillMergesWithTheSendersRecord()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Peer, "A", "B", "k:a", null, null, null, "text"), true);
        log.Add(new ChatMessage("2", AT.AddSeconds(1), ChatChannel.Peer, "unknown", "B", null, "k:b", null, null, "text"), false);

        var message = Assert.Single(log.Snapshot());
        Assert.Equal(("A", "k:b"), (message.From, message.ToKey));
    }

    [Fact]
    public void OneAgentUnderTwoNamesIsListedOnce()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Peer, "M", "uds:b", "k:m", null, null, null, "text"), true);
        log.Add(new ChatMessage("2", AT.AddSeconds(1), ChatChannel.Peer, "M", "B", "k:m", "k:b", null, null, "text"), false);
        log.Add(new ChatMessage("3", AT.AddSeconds(2), ChatChannel.Peer, "M", "uds:b", "k:m", null, null, null, "text"), true);

        var message = Assert.Single(log.Snapshot());
        Assert.Equal("B", message.To);
        Assert.Equal(1, message.Recipients);
    }

    [Fact]
    public void EveryoneCountsRecipientsNotCommasInAName()
    {
        var oneAgent = new ChatMessage("1", AT, ChatChannel.Peer, "M", "fix the door, the key, the lock, and the bar", "k:m", "k:b", null, null, "text");
        var log = new ChatLog();
        foreach (var (name, index) in new[] { "A", "B", "C", "D" }.Select((n, i) => (n, i)))
        {
            log.Add(new ChatMessage("m" + index, AT.AddSeconds(index), ChatChannel.Peer, "M", name, "k:m", null, null, null, "all of you"), true);
        }

        Assert.Equal(oneAgent.To, ChatView.Recipients(oneAgent));
        Assert.Equal("EVERYONE (4)", ChatView.Recipients(Assert.Single(log.Snapshot())));
    }

    [Theory]
    [InlineData(true, "claude:m", true)]
    [InlineData(false, "claude:m", false)]
    [InlineData(true, null, false)]
    public void TheMasterAgentFilterGoesWithHisChip(bool isChipOn, string? masterAgentKey, bool expected)
    {
        Assert.Equal(expected, ChatView.ShowsOnlyMasterAgent(isChipOn, masterAgentKey));
    }

    [Fact]
    public void SameTextHoursApartStaysTwoMessages()
    {
        var log = new ChatLog();
        log.Add(new ChatMessage("1", AT, ChatChannel.Peer, "A", "B", null, null, null, null, "ok"), true);
        log.Add(new ChatMessage("2", AT.AddHours(2), ChatChannel.Peer, "A", "B", null, null, null, null, "ok"), true);

        Assert.Equal(2, log.Snapshot().Count);
    }
}

public sealed class OrchestratorTests
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void InboxRowsAreParsedLikeOrchPyWritesThem()
    {
        var channel = InboxParser.Parse("Message on parser-pull from PARSER WITH WA [claude:808:1]:\nhello\nworld\n(reply with: orch.cmd msg --to parser-pull \"...\")");
        var direct = InboxParser.Parse("Message from  [codex:5:1]:\nthanks\n(reply with: orch.cmd msg --to codex:5:1 \"...\")");
        var system = InboxParser.Parse("The user took the editor.");

        Assert.Equal((InboxKind.Channel, "PARSER WITH WA", "claude:808:1", "parser-pull", "hello\nworld"), (channel.Kind, channel.SenderName, channel.SenderOwner, channel.Work, channel.Body));
        Assert.Equal((InboxKind.Direct, (string?)null, "codex:5:1", "thanks"), (direct.Kind, direct.SenderName, direct.SenderOwner, direct.Body));
        Assert.Equal(InboxKind.System, system.Kind);
    }

    [Fact]
    public void TheViewLooksOwnersUpUnderTheKeyTheirNamesAreStoredWith()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "orch-status.json"), """{"lane":{"owner":"claude:1:2","kind":"PIE"},"queue":[{"owner":"claude:3:4","kind":"Build","position":1}]}""");
            var reader = new OrchestratorReader(dir);
            reader.Poll(new ChatLog(), 1, key => key, NOW);
            var names = new Dictionary<string, string> { ["orch:claude:1:2"] = "spec", ["orch:claude:3:4"] = "parserFIX" };

            var view = reader.View(NOW, key => names.GetValueOrDefault(key, "unnamed"));

            Assert.Equal("spec", view?.Lane?.Name);
            Assert.Equal("parserFIX", Assert.Single(view!.Queue).Name);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static OrchestratorReader ReaderOf(string dir, string feed)
    {
        File.WriteAllText(Path.Combine(dir, "orch-status.json"), feed);
        var reader = new OrchestratorReader(dir);
        reader.Poll(new ChatLog(), 1, key => key, NOW);
        return reader;
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void AQueueEntryIsBehindWhatItWantsNotWhateverIsAheadOfIt()
    {
        var dir = TempDir();
        try
        {
            var reader = ReaderOf(dir, """
                {"lane":{"id":"h","owner":"holder","kind":"PIE","lane":"X"},
                 "grants":[{"id":"h","owner":"holder","kind":"PIE","state":"active","lane":"X"}],
                 "queue":[{"id":"d","owner":"packager","kind":"Deploy","lane":"","position":1},
                          {"id":"a","owner":"first","kind":"Build","lane":"X","position":1},
                          {"id":"b","owner":"second","kind":"PIE","lane":"X","position":2}]}
                """);

            Assert.Null(reader.LaneFor("packager", NOW).QueuedBehindOwner);
            Assert.Equal("holder", reader.LaneFor("first", NOW).QueuedBehindOwner);
            Assert.Equal("first", reader.LaneFor("second", NOW).QueuedBehindOwner);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TwoSharedGrantsDoNotQueueBehindEachOther()
    {
        var dir = TempDir();
        try
        {
            var reader = ReaderOf(dir, """
                {"grants":[{"id":"t","owner":"tester","kind":"Test","state":"active","lane":"S"}],
                 "queue":[{"id":"u","owner":"queued","kind":"Test","lane":"S","position":1},
                          {"id":"p","owner":"pie","kind":"PIE","lane":"X","position":1}]}
                """);

            Assert.Null(reader.LaneFor("queued", NOW).QueuedBehindOwner);
            Assert.Equal("queued", reader.LaneFor("pie", NOW).QueuedBehindOwner);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AnOlderTaskThatFellOutOfTheFeedIsStillRead()
    {
        var dir = TempDir();
        try
        {
            var created = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "orch.db"), Pooling = false }.ToString();
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(created))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = $"""
                    CREATE TABLE tasks (id TEXT, owner TEXT, title TEXT, state TEXT, next_step TEXT, blocked_on TEXT, updated REAL, why TEXT);
                    CREATE TABLE owners (owner TEXT, kind TEXT, pid INTEGER, session_id TEXT, title TEXT, cwd TEXT);
                    CREATE TABLE inbox (id INTEGER, owner TEXT, created REAL, text TEXT);
                    CREATE TABLE grants (id TEXT, owner TEXT, kind TEXT, resources TEXT, purpose TEXT, implicit INTEGER, state TEXT, queued_at REAL, acquired_at REAL, released_at REAL);
                    CREATE TABLE meta (key TEXT, value TEXT);
                    INSERT INTO tasks VALUES ('old', 'claude:1:1', 'Posing pages', 'blocked', '', 'user', {NOW.AddDays(-1).ToUnixTimeSeconds()}, 'which pose?');
                    INSERT INTO tasks VALUES ('done', 'claude:2:2', 'Closed', 'done', '', '', {NOW.ToUnixTimeSeconds()}, '');
                    INSERT INTO tasks VALUES ('test', 'claude:3:3', 'Retry logic', 'blocked', '', 'user-test', {NOW.AddDays(-1).ToUnixTimeSeconds()}, 'try the app');
                    """;
                command.ExecuteNonQuery();
            }

            var reader = ReaderOf(dir, """{"tasks":[{"id":"other","owner":"claude:9:9","title":"Not mine","state":"in_progress","updated":1}]}""");

            var lane = reader.LaneFor("claude:1:1", NOW);
            Assert.Equal("Posing pages", lane.TaskTitle);
            Assert.True(lane.TaskBlockedOnUser);
            Assert.Equal("which pose?", lane.TaskWhy);
            Assert.Null(reader.LaneFor("claude:2:2", NOW).TaskTitle);
            var testing = reader.LaneFor("claude:3:3", NOW);
            Assert.True(testing.TaskWaitsOnUserTest);
            Assert.False(testing.TaskBlockedOnUser);
            Assert.Equal("try the app", testing.TaskWhy);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void UnreadMailIsWhatDrainInboxWouldStillDeliver()
    {
        var dir = TempDir();
        try
        {
            var created = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "orch.db"), Pooling = false }.ToString();
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(created))
            {
                db.Open();
                using var command = db.CreateCommand();
                var at = NOW.ToUnixTimeSeconds();
                command.CommandText = $$"""
                    CREATE TABLE tasks (id TEXT, owner TEXT, title TEXT, state TEXT, next_step TEXT, blocked_on TEXT, updated REAL, why TEXT);
                    CREATE TABLE owners (owner TEXT, kind TEXT, pid INTEGER, session_id TEXT, title TEXT, cwd TEXT);
                    CREATE TABLE inbox (id INTEGER PRIMARY KEY, owner TEXT, created REAL, text TEXT, delivered INTEGER DEFAULT 0);
                    CREATE TABLE grants (id TEXT, owner TEXT, kind TEXT, resources TEXT, purpose TEXT, implicit INTEGER, state TEXT, queued_at REAL, acquired_at REAL, released_at REAL);
                    CREATE TABLE meta (key TEXT, value TEXT);
                    INSERT INTO inbox VALUES (1, 'agent:astra-cache-layer', {{at}}, 'Message on cache-layer from Cache rework [claude:909:1]:' || char(10) || '# round 5', 0);
                    INSERT INTO inbox VALUES (2, 'agent:astra-cache-layer', {{at}}, 'Message on cache-layer from Cache rework [claude:909:1]:' || char(10) || '# round 4', 1);
                    INSERT INTO inbox VALUES (3, 'claude:909:1', {{at}}, 'Message on cache-layer from  [agent:astra-cache-layer]:' || char(10) || 'round 5 is ready', 2);
                    INSERT INTO inbox VALUES (4, 'channel:cache-layer', {{at}}, 'Message on cache-layer from Cache rework [claude:909:1]:' || char(10) || '# the brief', 0);
                    """;
                command.ExecuteNonQuery();
            }

            var unread = ReaderOf(dir, "{}").Unread.OrderBy(m => m.Id).ToList();

            Assert.Equal([1L, 3L], unread.Select(m => m.Id));
            Assert.Equal(("agent:astra-cache-layer", "claude:909:1", "Cache rework", "cache-layer"), (unread[0].Owner, unread[0].SenderOwner, unread[0].SenderName, unread[0].Work));
            Assert.Equal("agent:astra-cache-layer", unread[1].SenderOwner);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(true, 5, true)]
    [InlineData(false, 5, false)]
    [InlineData(true, 120, false)]
    public void TheDaemonIsUpOnlyWhileItsFeedIsFreshAndSaysSo(bool saysAlive, int feedAgeSeconds, bool expected)
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var generatedAt = NOW.AddSeconds(-feedAgeSeconds).ToUnixTimeSeconds();
            var alive = saysAlive ? "true" : "false";
            File.WriteAllText(Path.Combine(dir, "orch-status.json"), $$$"""{"generatedAt":{{{generatedAt}}},"daemon":{"alive":{{{alive}}}}}""");
            var reader = new OrchestratorReader(dir);
            reader.Poll(new ChatLog(), 1, key => key, NOW);

            var view = reader.View(NOW, key => key);

            Assert.Equal(expected, view!.IsDaemonUp(NOW));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LaneDayCountsHeldAndWaitedTime()
    {
        var grants = new[]
        {
            new GrantRow("1", "a", "Build", true, "", false, "done", NOW.AddMinutes(-40), NOW.AddMinutes(-30), NOW.AddMinutes(-10)),
            new GrantRow("2", "b", "PIE", true, "", false, "queued", NOW.AddMinutes(-5), null, null),
            new GrantRow("3", "a", "P4", false, "", true, "done", NOW.AddMinutes(-3), NOW.AddMinutes(-3), NOW.AddMinutes(-3)),
        };

        var day = LaneMetrics.Today(grants, NOW);

        Assert.Equal(20 * 60, day.BusySeconds);
        Assert.Equal(1, day.Builds);
        Assert.Equal(10 * 60, day.Owners["a"].WaitedSeconds);
        Assert.Equal(5 * 60, day.Owners["b"].WaitedSeconds);
    }
}

public sealed class PageZoomTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100)]
    [InlineData(double.NaN)]
    public void ADamagedZoomFallsBackToTheDefault(double stored)
    {
        Assert.Equal(PageZoom.DEFAULT, PageZoom.Usable(stored));
    }

    [Fact]
    public void AChosenZoomIsKept()
    {
        Assert.Equal(0.67, PageZoom.Usable(0.67));
    }

    [Fact]
    public void AnOlderStateFileGetsTheDefaultAndAChosenZoomSurvivesARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-zoom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "state.json");
            File.WriteAllText(path, """{"Settings":{"HistoryHours":12}}""");
            var store = ManagerStore.Load(path);
            Assert.Equal(PageZoom.DEFAULT, store.Settings.Zoom);

            store.Change(data => data.Settings.Zoom = 0.67);
            store.SaveIfDirty();

            Assert.Equal(0.67, ManagerStore.Load(path).Settings.Zoom);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public sealed class TokenRateTests
{
    [Fact]
    public void RateRisesWithTokensAndDecaysWithout()
    {
        var rates = new TokenRates();
        var start = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        rates.Sample("a", 1_000, start);

        var (busy, history) = rates.Sample("a", 41_000, start.AddSeconds(1));
        var (quiet, _) = rates.Sample("a", 41_000, start.AddSeconds(5));

        Assert.True(busy > 0);
        Assert.True(quiet < busy);
        Assert.Equal(TokenRates.HISTORY, history.Count);
        Assert.Equal(busy, history[^1]);
    }
}

public sealed class UsageProfileTests
{
    [Fact]
    public void ProfileCoversTheWholeSession()
    {
        var tracker = new AgentManager.Core.Transcripts.SessionTracker();
        var start = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        tracker.Usage(start, "m1", 100, 0, 0, 0);
        tracker.Usage(start.AddHours(3), "m2", 900, 0, 0, 0);

        var profile = tracker.UsageProfile(start.AddHours(3), 90);

        Assert.Equal(90, profile.Count);
        Assert.Equal(100, profile[0]);
        Assert.Equal(900, profile[^1]);
        Assert.Equal(1000, profile.Sum());
    }
}

public sealed class LauncherTests
{
    [Theory]
    [InlineData("CLAUDE_CODE_CHILD_SESSION", true)]
    [InlineData("CLAUDECODE", true)]
    [InlineData("CLAUDE_CODE_MESSAGING_SOCKET", true)]
    [InlineData("CODEX_THREAD_ID", true)]
    [InlineData("CLAUDE_PID", true)]
    [InlineData("NO_COLOR", true)]
    [InlineData("TERM", true)]
    [InlineData("COLORTERM", true)]
    [InlineData("GIT_PAGER", true)]
    [InlineData("PATH", false)]
    public void OnlySessionVariablesAreDropped(string name, bool isSession)
    {
        Assert.Equal(isSession, AgentManager.Core.Windows.Launcher.IsSessionVariable(name));
    }
}

public sealed class CrashRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedOrMissingPrimaryRecoversCategoriesAndKeepsThePreviousGoodCopy(bool missing)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            var store = ManagerStore.Load(path);
            store.Change(data => data.Canvas.Categories.Add(new CanvasCategory { Name = "Frontend" }));
            store.SaveIfDirty();
            store.Change(data => data.Settings.SoundOn = false);
            store.SaveIfDirty();
            if (missing)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllBytes(path, new byte[1024]);
            }

            var recovered = ManagerStore.Load(path);
            Assert.Equal("Frontend", recovered.Read(data => Assert.Single(data.Canvas.Categories).Name));
            recovered.SaveIfDirty();
            Assert.Equal("Frontend", ManagerStore.Load(path).Read(data => Assert.Single(data.Canvas.Categories).Name));
            Assert.Equal("Frontend", ManagerStore.Load(path + ".bak").Read(data => Assert.Single(data.Canvas.Categories).Name));
            if (!missing)
            {
                Assert.Equal(new byte[1024], File.ReadAllBytes(Assert.Single(dir.GetFiles("*.damaged-*")).FullName));
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void NoUsableCopyLeavesTheOriginalAvailableForRecovery()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            File.WriteAllText(path, "{");
            var store = ManagerStore.Load(path);
            store.Change(data => data.Settings.HistoryHours++);
            store.SaveIfDirty();
            Assert.Equal("{", File.ReadAllText(path));
            Assert.Contains("cannot be saved", store.PersistenceWarning);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void ACompleteInterruptedWriteRecoversEvenBeforeTheFirstInstall()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            File.WriteAllText(path + ".tmp", """{"Settings":{"HistoryHours":42}}""");
            var recovered = ManagerStore.Load(path);
            recovered.SaveIfDirty();
            Assert.Equal(42, ManagerStore.Load(path).Settings.HistoryHours);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
