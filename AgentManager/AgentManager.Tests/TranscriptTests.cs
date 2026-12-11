using System.Text;
using AgentManager.Core.Chat;
using AgentManager.Core.Claude;
using AgentManager.Core.Codex;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;
using AgentManager.Core;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

public sealed class JsonlTailTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "am-tail-" + Guid.NewGuid().ToString("N") + ".jsonl");

    [Fact]
    public void HoldsBackAPartialLineUntilItsNewlineArrives()
    {
        File.WriteAllText(path, "{\"a\":1}\r\n{\"b\":");
        var tail = new JsonlTail(path);

        var first = tail.ReadNewLines().Select(l => Encoding.UTF8.GetString(l.Span)).ToList();
        File.AppendAllText(path, "2}\n");
        var second = tail.ReadNewLines().Select(l => Encoding.UTF8.GetString(l.Span)).ToList();

        Assert.Equal(["{\"a\":1}"], first);
        Assert.Equal(["{\"b\":2}"], second);
        Assert.Empty(tail.ReadNewLines());
    }

    public void Dispose()
    {
        File.Delete(path);
    }
}

/// <summary>Built like the real thing: a registry file for a live process, a transcript and a subagent, read by the real source.</summary>
public sealed class RegistryBusyTests : IDisposable
{
    private const string SESSION = "11111111-2222-3333-4444-555555555555";

    private readonly string dir = Path.Combine(Path.GetTempPath(), "am-registry-" + Guid.NewGuid().ToString("N"));

    private readonly string transcript;

    private readonly DateTimeOffset now = DateTimeOffset.Now;

    public RegistryBusyTests()
    {
        var project = Path.Combine(dir, "projects", "C--work");
        var subagents = Path.Combine(project, SESSION, "subagents");
        Directory.CreateDirectory(subagents);
        Directory.CreateDirectory(Path.Combine(dir, "sessions"));
        transcript = Path.Combine(project, SESSION + ".jsonl");
        File.WriteAllText(Path.Combine(subagents, "agent-abc.meta.json"), """{"agentType":"general","description":"sub","finished":false}""");
        File.WriteAllText(Path.Combine(subagents, "agent-abc.jsonl"), Line($$$"""{"type":"assistant","timestamp":"{{{Stamp(-5)}}}","isSidechain":true,"message":{"content":[{"type":"text","text":"working"}]}}"""));
        var pid = Environment.ProcessId;
        var start = ProcessTable.Capture().StartTime(pid);
        File.WriteAllText(Path.Combine(dir, "sessions", pid + ".json"), $$$"""{"pid":{{{pid}}},"procStart":{{{start}}},"sessionId":"{{{SESSION}}}","cwd":"C:/work","status":"busy","startedAt":{{{now.AddHours(-1).ToUnixTimeMilliseconds()}}},"statusUpdatedAt":{{{now.AddMinutes(-30).ToUnixTimeMilliseconds()}}}}""");
        Append($$$"""{"type":"user","timestamp":"{{{Stamp(-60)}}}","message":{"role":"user","content":"look at the footer"}}""");
    }

    private string Stamp(int secondsFromNow)
    {
        return now.AddSeconds(secondsFromNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Line(string json)
    {
        return json + "\n";
    }

    private void Append(string json)
    {
        File.AppendAllText(transcript, Line(json));
    }

    private void EndTurn(string text)
    {
        Append($$$"""{"type":"assistant","timestamp":"{{{Stamp(-30)}}}","message":{"id":"m1","stop_reason":"end_turn","content":[{"type":"text","text":{{{System.Text.Json.JsonSerializer.Serialize(text)}}}}]}}""");
    }

    private AgentSnapshot Read()
    {
        var source = new ClaudeSource(dir);
        var store = AgentManager.Core.State.ManagerStore.InMemory();
        source.Poll(ProcessTable.Capture(), new ChatLog(), store, now);
        return source.Snapshots(now).Single();
    }

    [Fact]
    public void ATurnThatEndedOnAQuestionIsRedWithASubagentRunningAndTheRegistryBusy()
    {
        EndTurn("It's built. Should a tap catch him too?");

        var agent = Read();

        Assert.False(agent.IsWorking);
        Assert.True(agent.IsProcessBusy);
        Assert.Equal(1, agent.RunningSubagents);
        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }

    [Fact]
    public void ATurnThatEndedOnARequestIsRedWithASubagentRunningAndTheRegistryBusy()
    {
        EndTurn("The pose is ready. Your call:");

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(Read(), null).State);
    }

    [Fact]
    public void ATurnThatEndedAskingNothingStaysGreenWhileItsSubagentRuns()
    {
        EndTurn("A subagent is on it; I'll report when it hands back.");

        var verdict = StateClassifier.Classify(Read(), null);

        Assert.Equal(AgentState.Working, verdict.State);
        Assert.Equal("1 subagents running", verdict.Reason);
    }

    [Theory]
    [InlineData("""{"type":"api-request","querySource":"repl_main_thread"}""")]
    [InlineData("""{"type":"user","timestamp":"2026-11-02T22:00:00Z","message":{"role":"user","content":"<task-notification>\n<status>completed</status></task-notification>"}}""")]
    [InlineData("""{"type":"user","isMeta":true,"timestamp":"2026-11-02T22:00:00Z","message":{"role":"user","content":"Stop hook feedback: keep going"}}""")]
    [InlineData("""{"type":"assistant","timestamp":"2026-11-02T22:00:00Z","message":{"id":"m2","content":[{"type":"thinking","thinking":""}]}}""")]
    public void AnAgentWokenAfterItsTurnReadsAsWorkingAgain(string wake)
    {
        EndTurn("Should a tap catch him too?");
        Append(wake);

        var agent = Read();

        Assert.True(agent.IsWorking);
        Assert.NotEqual(AgentState.NeedsInput, StateClassifier.Classify(agent, null).State);
    }

    [Theory]
    [InlineData("""{"type":"user","isMeta":true,"timestamp":"2026-11-02T22:00:00Z","message":{"role":"user","content":"<system-reminder>a note</system-reminder>"}}""")]
    [InlineData("""{"type":"system","subtype":"local_command","content":"<command-name>/rename</command-name>"}""")]
    [InlineData("""{"type":"system","subtype":"turn_duration","durationMs":1}""")]
    [InlineData("""{"type":"api-request","querySource":"away_summary"}""")]
    public void LinesThatDoNotMeanTheAgentRunsAgainLeaveItAtItsPrompt(string line)
    {
        EndTurn("Should a tap catch him too?");
        Append(line);

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(Read(), null).State);
    }

    [Fact]
    public void ANewPromptWhileItsSubagentRunsReadsAsWorking()
    {
        EndTurn("Should a tap catch him too?");
        Append($$$"""{"type":"user","timestamp":"{{{Stamp(-1)}}}","message":{"role":"user","content":"yes"}}""");

        Assert.True(Read().IsWorking);
    }

    public void Dispose()
    {
        Directory.Delete(dir, true);
    }
}

public sealed class AstraTitleTests
{
    [Theory]
    [InlineData(AgentKind.Codex, "Astra: login-flow", false, true)]
    [InlineData(AgentKind.Codex, "Astra: login-flow", true, false)]
    [InlineData(AgentKind.Claude, "Astra: login-flow", false, false)]
    [InlineData(AgentKind.Codex, "Astra", false, false)]
    [InlineData(AgentKind.Codex, "Astra review of the door", false, false)]
    [InlineData(AgentKind.Codex, "Run orch inbox command", false, false)]
    [InlineData(AgentKind.Codex, null, false, false)]
    public void OnlyAClosedAstraWindowLeavesNoCard(AgentKind kind, string? name, bool isAlive, bool expected)
    {
        Assert.Equal(expected, BridgeRules.LeavesNoClosedCard(kind, name, isAlive));
    }

    [Fact]
    public void ThePromptAReopenedAstraIsGivenStillTitlesItsCard()
    {
        var card = BridgeRules.AstraTitle("Run Tools/Orchestrator/orch.cmd --as astra-login-flow inbox login-flow and do what it says. Put --as astra-login-flow before the command word on every orch.cmd call in this job.");

        Assert.Equal("Astra: login-flow", card);
        Assert.True(BridgeRules.LeavesNoClosedCard(AgentKind.Codex, card, false));
    }

    [Theory]
    [InlineData("Run Tools/Orchestrator/orch.cmd --as astra-login-flow inbox login-flow and do what it says. Put --as astra-login-flow before the command word on every orch.cmd call in this job.", "Astra: login-flow")]
    [InlineData("Run Tools/Orchestrator/orch.cmd --as astra-export-csv inbox export-csv and do what it says.", "Astra: export-csv")]
    [InlineData("Run the game and check the door", null)]
    [InlineData("Run Tools/Orchestrator/orch.cmd inbox login-flow", null)]
    [InlineData(null, null)]
    public void AnAstraWindowIsTitledByItsChannel(string? firstPrompt, string? expected)
    {
        Assert.Equal(expected, BridgeRules.AstraTitle(firstPrompt));
    }

    [Fact]
    public void ALongChannelCutOffInTheStoredPromptStillGivesTheTitle()
    {
        var channel = new string('x', 90);
        var stored = Json.OneLine($"Run Tools/Orchestrator/orch.cmd --as astra-{channel} inbox {channel} and do what it says.", 120);

        Assert.StartsWith("Astra: xxx", BridgeRules.AstraTitle(stored));
    }
}

public sealed class PromptNumberTests
{
    [Fact]
    public void PromptsQueuedTogetherShareATimestampButNotANumber()
    {
        var tracker = new SessionTracker();
        var at = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

        tracker.Prompt(at, "the search box is empty");
        tracker.Prompt(at, "please put the old results back");

        Assert.Equal([1, 2], tracker.RecentPrompts.Select(p => p.Number));
    }
}

public sealed class FailedBackgroundCommandTests
{
    [Fact]
    public void AServerThatFailedToStartIsNotLeftRunning()
    {
        var tracker = new SessionTracker();
        var at = new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
        tracker.ToolStart(at, "c", "Bash", "serve", Activity.Tools);
        tracker.BackgroundStart("c", at, isServer: true);

        tracker.ToolEnd(at.AddSeconds(1), "c", isError: true);

        Assert.Equal(0, tracker.RunningServersSince(at.AddHours(-1)));
    }
}

public sealed class ClaudeLinesTests
{
    private static readonly ClaudeChatContext CONTEXT = new("claude:me", "me", address => (address == "uds:peer" ? "peer-session" : address, address == "uds:peer" ? "claude:peer" : null));

    private static void Apply(string json, SessionTracker? tracker, ChatLog chat, string id = "1")
    {
        ClaudeLines.Apply(Encoding.UTF8.GetBytes(json), id, tracker, CONTEXT, chat);
    }

    [Fact]
    public void SendMessageBecomesAnOutgoingChatMessage()
    {
        var chat = new ChatLog();
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"tool_use","id":"tu1","name":"SendMessage","input":{"to":"uds:peer","summary":"hi","message":"hello there"}}]}}""", null, chat);

        var message = Assert.Single(chat.Snapshot());
        Assert.Equal(ChatChannel.Peer, message.Channel);
        Assert.Equal("me", message.From);
        Assert.Equal("peer-session", message.To);
        Assert.Equal("claude:peer", message.ToKey);
        Assert.Equal("hello there", message.Text);
    }

    [Fact]
    public void QueuedEnvelopeIsAnIncomingMessageAndMergesWithTheSendersRecord()
    {
        var chat = new ChatLog();
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"tool_use","id":"tu1","name":"SendMessage","input":{"to":"uds:peer","message":"same text"}}]}}""", null, chat);
        Apply("""{"type":"queue-operation","operation":"enqueue","timestamp":"2026-11-01T10:00:01Z","content":"<cross-session-message from=\"uds:x\" from-name=\"other\">\nsame text\n</cross-session-message>"}""", null, chat, "2");

        var message = Assert.Single(chat.Snapshot());
        Assert.Equal("me", message.From);
    }

    [Fact]
    public void SubagentHandBackFrameIsStripped()
    {
        var body = EnvelopeParser.CleanBody("[Subagent hand-back] The text below is the report. The report follows:\n  Summary: done\n  - item");

        Assert.Equal("Summary: done\n- item", body);
    }

    [Fact]
    public void UsageIsCountedOncePerMessage()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        var line = """{"type":"assistant","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","model":"claude-opus-9-9","usage":{"input_tokens":10,"cache_read_input_tokens":100,"cache_creation_input_tokens":5,"output_tokens":7},"content":[{"type":"text","text":"a"}]}}""";
        Apply(line, tracker, chat);
        Apply(line, tracker, chat);

        Assert.Equal(122, tracker.TotalTokens);
        Assert.Equal(115, tracker.Context);
        Assert.Equal("Opus 9.9", ClaudeSource.PrettyModel(tracker.Model));
    }

    [Theory]
    [InlineData("gpt-9.9-astra", "Astra 9.9")]
    [InlineData("gpt-9.9", "GPT 9.9")]
    [InlineData("gpt-9.9-codex-max", "Codex max 9.9")]
    [InlineData("o4-mini", "o4-mini")]
    [InlineData(null, "")]
    public void CodexModelShortensForTheFarZoom(string? model, string expected)
    {
        Assert.Equal(expected, CodexSource.ShortModel(model));
    }

    private static readonly DateTimeOffset PROCESS_START = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private static (SessionTracker Tracker, ChatLog Chat) StartBackgroundListener()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"content":"get the poses up"}}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:05Z","message":{"id":"m1","content":[{"type":"tool_use","id":"bg1","name":"Bash","input":{"command":"Tools/Orchestrator/orch.cmd inbox --wait 300","run_in_background":true}}]}}""", tracker, chat);
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:06Z","toolUseResult":{"backgroundTaskId":"task1"},"message":{"content":[{"type":"tool_result","tool_use_id":"bg1","content":"running in background"}]}}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:10Z","message":{"id":"m2","stop_reason":"end_turn","content":[{"type":"text","text":"Waiting on Astra."}]}}""", tracker, chat);
        return (tracker, chat);
    }

    [Fact]
    public void BackgroundCommandOutlivesItsToolCallAndTheTurn()
    {
        var (tracker, _) = StartBackgroundListener();

        Assert.Equal(1, tracker.RunningCommandsSince(PROCESS_START));
        Assert.Equal(BridgeRules.ANY_CHANNEL, tracker.ListeningSince(PROCESS_START));
    }

    [Fact]
    public void TaskNotificationEndsABackgroundCommand()
    {
        var (tracker, chat) = StartBackgroundListener();

        Apply("""{"type":"queue-operation","operation":"enqueue","timestamp":"2026-11-01T10:05:00Z","content":"<task-notification>\n<task-id>task1</task-id>\n<tool-use-id>bg1</tool-use-id>\n<status>completed</status>\n</task-notification>"}""", tracker, chat);

        Assert.Equal(0, tracker.RunningCommandsSince(PROCESS_START));
        Assert.Null(tracker.ListeningSince(PROCESS_START));
    }

    [Fact]
    public void ANotificationWrittenBeforeItsCallStillEndsTheCommand()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"content":"get the poses up"}}""", tracker, chat);
        Apply("""{"type":"queue-operation","operation":"enqueue","timestamp":"2026-11-01T10:00:06Z","content":"<task-notification>\n<task-id>task1</task-id>\n<tool-use-id>bg1</tool-use-id>\n<status>completed</status>\n</task-notification>"}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:05Z","message":{"id":"m1","content":[{"type":"tool_use","id":"bg1","name":"Bash","input":{"command":"Tools/Orchestrator/orch.cmd inbox --wait 300","run_in_background":true}}]}}""", tracker, chat);

        Assert.Equal(0, tracker.RunningCommandsSince(PROCESS_START));
        Assert.Null(tracker.ListeningSince(PROCESS_START));
    }

    [Fact]
    public void TaskStopEndsABackgroundCommand()
    {
        var (tracker, chat) = StartBackgroundListener();

        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:05:00Z","message":{"id":"m3","content":[{"type":"tool_use","id":"s1","name":"TaskStop","input":{"task_id":"task1"}}]}}""", tracker, chat);

        Assert.Equal(0, tracker.RunningCommandsSince(PROCESS_START));
    }

    [Fact]
    public void BackgroundCommandFromAnEarlierProcessDoesNotCount()
    {
        var (tracker, _) = StartBackgroundListener();
        var resumedAt = new DateTimeOffset(2026, 11, 1, 11, 0, 0, TimeSpan.Zero);

        Assert.Equal(0, tracker.RunningCommandsSince(resumedAt));
        Assert.Null(tracker.ListeningSince(resumedAt));
    }

    [Fact]
    public void ABackgroundServerIsNotCountedAsWorkAndEndsLikeAnyOther()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:05Z","message":{"id":"m1","content":[{"type":"tool_use","id":"bg1","name":"PowerShell","input":{"command":"python -I C:\\skills\\picks\\serve.py","run_in_background":true}}]}}""", tracker, chat);

        Assert.Equal(0, tracker.RunningCommandsSince(PROCESS_START));
        Assert.Equal(1, tracker.RunningServersSince(PROCESS_START));

        tracker.BackgroundEnd("bg1");
        Assert.Equal(0, tracker.RunningServersSince(PROCESS_START));
    }

    [Theory]
    [InlineData("python -I C:\\x\\picks\\serve.py", true)]
    [InlineData("python -m http.server 8080", true)]
    [InlineData("npm run dev", true)]
    [InlineData("UnrealEditor.exe MyGame.uproject -server -log", false)]
    [InlineData("MyGameServer.exe -log", false)]
    [InlineData("python build_server.py", false)]
    [InlineData("Tools/Orchestrator/orch.cmd inbox --wait 300", false)]
    [InlineData("dotnet build AgentManager.sln", false)]
    public void WhatCountsAsAServer(string command, bool expected)
    {
        Assert.Equal(expected, ActivityRules.IsServer(command));
    }

    [Fact]
    public void BackgroundCommandThatFailedToStartDoesNotCount()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:05Z","message":{"id":"m1","content":[{"type":"tool_use","id":"bg1","name":"Bash","input":{"command":"sleep 100","run_in_background":true}}]}}""", tracker, chat);
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:06Z","message":{"content":[{"type":"tool_result","tool_use_id":"bg1","is_error":true,"content":"denied"}]}}""", tracker, chat);

        Assert.Equal(0, tracker.RunningCommandsSince(PROCESS_START));
    }

    [Fact]
    public void AnsweredQuestionNoLongerCounts()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"content":"build it"}}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:05Z","message":{"id":"m1","content":[{"type":"tool_use","id":"q1","name":"AskUserQuestion","input":{"questions":[{"question":"Which shell?"}]}}]}}""", tracker, chat);
        Assert.True(tracker.PendingQuestion);
        Assert.Equal("Which shell?", tracker.QuestionText);

        Apply("""{"type":"user","timestamp":"2026-11-01T10:01:00Z","message":{"content":[{"type":"tool_result","tool_use_id":"q1","content":"WPF"}]}}""", tracker, chat);

        Assert.False(tracker.PendingQuestion);
        Assert.Null(tracker.QuestionAt);
    }

    [Fact]
    public void WrappersAreNotHumanPrompts()
    {
        var tracker = new SessionTracker();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"content":"<task-notification>done</task-notification>"}}""", tracker, new ChatLog());

        Assert.Null(tracker.LastPromptAt);
    }

    [Fact]
    public void ToolTimeIsSplitByWhatTheToolDid()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"content":"go"}}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:10Z","message":{"id":"m1","content":[{"type":"tool_use","id":"e1","name":"Edit","input":{"file_path":"C:/x/a.cs"}}]}}""", tracker, chat);
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:11Z","message":{"content":[{"type":"tool_result","tool_use_id":"e1"}]}}""", tracker, chat);
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:15Z","message":{"id":"m2","content":[{"type":"tool_use","id":"b1","name":"Bash","input":{"command":"dotnet build App"}}]}}""", tracker, chat);
        Apply("""{"type":"user","timestamp":"2026-11-01T10:01:15Z","message":{"content":[{"type":"tool_result","tool_use_id":"b1"}]}}""", tracker, chat);

        var split = tracker.Split;
        Assert.Equal(11, split.Code);
        Assert.Equal(4, split.Think);
        Assert.Equal(60, split.Build);
    }

    [Fact]
    public void AnEditorCallIsMarkedOnTheToolWhileItRuns()
    {
        var tracker = new SessionTracker();
        var chat = new ChatLog();
        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"tool_use","id":"u1","name":"mcp__unreal-mcp__call_tool","input":{}}]}}""", tracker, chat);
        Assert.True(tracker.CurrentTool?.UsesEditor);

        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:01Z","message":{"content":[{"type":"tool_result","tool_use_id":"u1"}]}}""", tracker, chat);
        Assert.Null(tracker.CurrentTool);

        Apply("""{"type":"assistant","timestamp":"2026-11-01T10:00:02Z","message":{"id":"m2","content":[{"type":"tool_use","id":"b1","name":"Bash","input":{"command":"git status"}}]}}""", tracker, chat);
        Assert.False(tracker.CurrentTool?.UsesEditor);
    }

    [Fact]
    public void EffortIsUnknownUntilAReplySaysIt()
    {
        var tracker = new SessionTracker();
        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:00Z","message":{"role":"user","content":"look at the footer"}}""", tracker, new ChatLog());
        Assert.Null(tracker.Effort);

        Apply("""{"type":"assistant","effort":"xhigh","timestamp":"2026-11-01T10:00:01Z","message":{"id":"m1","model":"claude-opus-9-9","content":[{"type":"text","text":"on it"}]}}""", tracker, new ChatLog());
        Assert.Equal("xhigh", tracker.Effort);
    }

    [Fact]
    public void EffortCommandShowsBeforeTheNextReplyWhichStaysTheTruth()
    {
        var tracker = new SessionTracker();
        Apply("""{"type":"assistant","effort":"low","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"text","text":"done"}]}}""", tracker, new ChatLog());

        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:05Z","message":{"role":"user","content":"<local-command-stdout>Set effort level to xhigh (saved as your default for new sessions): Deeper reasoning than high, just below maximum (on supported models)</local-command-stdout>"},"rowSource":"local"}""", tracker, new ChatLog());
        Assert.Equal("xhigh", tracker.Effort);

        Apply("""{"type":"assistant","effort":"high","timestamp":"2026-11-01T10:00:09Z","message":{"id":"m2","content":[{"type":"text","text":"ok"}]}}""", tracker, new ChatLog());
        Assert.Equal("high", tracker.Effort);
    }

    [Fact]
    public void AnEffortSettingThatNamesNoLevelShowsNothing()
    {
        var tracker = new SessionTracker();
        Apply("""{"type":"assistant","effort":"max","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"text","text":"done"}]}}""", tracker, new ChatLog());

        Apply("""{"type":"user","timestamp":"2026-11-01T10:00:05Z","message":{"role":"user","content":"<local-command-stdout>Set effort level to auto</local-command-stdout>"}}""", tracker, new ChatLog());

        Assert.Null(tracker.Effort);
    }

    [Fact]
    public void ASubagentsEffortStaysOffItsParent()
    {
        var tracker = new SessionTracker();
        Apply("""{"type":"assistant","effort":"high","timestamp":"2026-11-01T10:00:00Z","message":{"id":"m1","content":[{"type":"text","text":"done"}]}}""", tracker, new ChatLog());

        Apply("""{"type":"assistant","effort":"low","isSidechain":true,"timestamp":"2026-11-01T10:00:01Z","message":{"id":"m2","content":[{"type":"text","text":"sub"}]}}""", tracker, new ChatLog());

        Assert.Equal("high", tracker.Effort);
    }
}

public sealed class CodexLinesTests
{
    [Fact]
    public void EffortComesFromEachTurnsContext()
    {
        var thread = new CodexThread("x");
        Assert.Null(thread.Tracker.Effort);

        Apply(thread, """{"timestamp":"2030-01-01T10:00:00.000Z","ordinal":9,"type":"turn_context","payload":{"turn_id":"t1","cwd":"C:\\work","approval_policy":"on-request","model":"gpt-9.9-astra","collaboration_mode":{"mode":"default","settings":{"model":"gpt-9.9-astra","reasoning_effort":"high"}}}}""");
        Assert.Equal("high", thread.Tracker.Effort);

        Apply(thread, """{"timestamp":"2030-01-01T10:05:00.000Z","ordinal":253,"type":"turn_context","payload":{"turn_id":"t2","cwd":"C:\\work","model":"gpt-9.9-astra","collaboration_mode":{"mode":"default","settings":{"model":"gpt-9.9-astra","reasoning_effort":"xhigh"}}}}""");
        Assert.Equal("xhigh", thread.Tracker.Effort);
    }

    private static void Apply(CodexThread thread, string json, ChatLog? chat = null)
    {
        CodexLines.Apply(Encoding.UTF8.GetBytes(json), thread, chat ?? new ChatLog(), key => key);
    }

    [Fact]
    public void ItemsAreTimedByTheirOwnClock()
    {
        var thread = new CodexThread("x");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:00Z","type":"event_msg","payload":{"type":"task_started"}}""");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:30Z","type":"event_msg","payload":{"type":"item_completed","item":{"type":"FileChange"},"started_at_ms":1793527200000,"completed_at_ms":1793527205000}}""");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:40Z","type":"event_msg","payload":{"type":"item_completed","item":{"type":"CommandExecution","parsed_cmd":[{"cmd":"dotnet test Api.Tests"}]},"started_at_ms":1793527210000,"completed_at_ms":1793527240000}}""");

        Assert.Equal(5, thread.Tracker.Split.Code);
        Assert.Equal(30, thread.Tracker.Split.Test);
        Assert.True(thread.Tracker.TurnOpen);
    }

    [Fact]
    public void TokenCountReadsTheRunningTotals()
    {
        var thread = new CodexThread("x");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1000,"cached_input_tokens":600,"output_tokens":50},"last_token_usage":{"input_tokens":900},"model_context_window":258400}}}""");

        Assert.Equal(400, thread.Tracker.Input);
        Assert.Equal(600, thread.Tracker.CacheRead);
        Assert.Equal(1050, thread.Tracker.TotalTokens);
        Assert.Equal(900, thread.Tracker.Context);
        Assert.Equal(258400, thread.Tracker.ContextWindow);
    }

    [Fact]
    public void BlockingQuestionWaitsAndAsyncQuestionDoesNot()
    {
        var thread = new CodexThread("x");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:00Z","type":"response_item","payload":{"type":"function_call","name":"request_user_input","call_id":"c1","arguments":"{\"questions\":[{\"title\":\"Red or blue?\"}]}"}}""");
        Assert.True(thread.Tracker.PendingQuestion);

        Apply(thread, """{"timestamp":"2026-11-01T10:00:09Z","type":"response_item","payload":{"type":"function_call_output","call_id":"c1","output":"red"}}""");
        Apply(thread, """{"timestamp":"2026-11-01T10:00:10Z","type":"response_item","payload":{"type":"function_call","name":"request_user_input_async","call_id":"c2","arguments":"{\"questions\":[{\"title\":\"Keep going?\"}]}"}}""");

        Assert.False(thread.Tracker.PendingQuestion);
        Assert.Equal("Keep going?", thread.Tracker.QuestionText);
    }
}

public sealed class RulesTests
{
    [Theory]
    [InlineData("Build.bat MyGameEditor Win64 Development", Activity.Build)]
    [InlineData("dotnet test Api.Tests", Activity.Test)]
    [InlineData("python Tools/Orchestrator/tools/ue_python.py check.py", Activity.Test)]
    [InlineData("Tools/Orchestrator/orch.cmd acquire --kind PIE --wait 540", Activity.Lane)]
    [InlineData("git status", Activity.Tools)]
    public void CommandsAreClassified(string command, Activity expected)
    {
        Assert.Equal(expected, ActivityRules.ForCommand(command));
    }

    [Theory]
    [InlineData("mcp__unreal-mcp__call_tool", null, true)]
    [InlineData("mcp__unreal-mcp__list_toolsets", null, true)]
    [InlineData("Bash", "python Tools/Orchestrator/tools/ue_python.py check.py", true)]
    [InlineData("PowerShell", "curl.exe -s http://127.0.0.1:8000/mcp", true)]
    [InlineData("exec_command", "python Tools/Orchestrator/tools/ue_python.py check.py", true)]
    [InlineData("Bash", "Build.bat MyGameEditor Win64 Development", false)]
    [InlineData("Bash", "git status", false)]
    [InlineData("Read", "ue_python.py", false)]
    public void EditorCallsAreRecognised(string name, string? command, bool expected)
    {
        Assert.Equal(expected, ActivityRules.UsesEditor(name, command));
    }

    [Theory]
    [InlineData("Done. Want me to build it?", true)]
    [InlineData("**Should I push?**", true)]
    [InlineData("Why does it fail? Because the path is wrong.\nFixed it.", false)]
    [InlineData("```\nis this code?\n```\nAll good.", false)]
    public void QuestionsAreFoundAtTheEnd(string text, bool asks)
    {
        Assert.Equal(asks, Questions.Find(text) is not null);
    }
}

public sealed class BridgeRulesTests
{
    [Fact]
    public void APostOnAChannelReachesEveryoneButItsSender()
    {
        var members = new Dictionary<string, string> { ["claude:1"] = "login agent", ["agent:astra-login"] = "Astra" };

        Assert.Equal("Astra", BridgeRules.Audience(members, "claude:1"));
        Assert.Equal("login agent", BridgeRules.Audience(members, "agent:astra-login"));
    }

    [Fact]
    public void AChannelNobodyElseJoinedSaysSoInsteadOfNamingItself()
    {
        var members = new Dictionary<string, string> { ["claude:1"] = "login agent" };

        Assert.Equal(BridgeRules.NOBODY_YET, BridgeRules.Audience(members, "claude:1"));
    }

    [Fact]
    public void SeveralWindowsOfOneAstraCountOnceInAnAudience()
    {
        var members = new Dictionary<string, string> { ["claude:1"] = "login agent", ["agent:astra-a"] = "Astra", ["codex:2"] = "Astra", ["claude:3"] = "docs agent" };

        Assert.Equal("Astra, docs agent", BridgeRules.Audience(members, "claude:1"));
    }

    [Theory]
    [InlineData("Tools/Orchestrator/orch.cmd inbox parser-pull --wait 540", "parser-pull")]
    [InlineData("until out=$(Tools/Orchestrator/orch.cmd inbox --wait 300); [ \"$out\" != \"inbox empty\" ]; do :; done", "*")]
    [InlineData("Saved/Orchestration/run/7/orch.exe inbox test-docs --wait 60", "test-docs")]
    [InlineData("Tools/Orchestrator/orch.cmd inbox parser-pull", null)]
    [InlineData("Tools/Orchestrator/orch.cmd msg --to parser-pull \"hi\"", null)]
    public void ListeningCommandsNameTheirChannel(string command, string? channel)
    {
        Assert.Equal(channel, BridgeRules.ListenChannel(command));
    }

    private static readonly DateTimeOffset NOW = new(2026, 11, 2, 22, 0, 0, TimeSpan.Zero);

    private static readonly BridgePeer ASTRA = new("Astra", true);

    private static readonly BridgePeer ASTRA_GONE = ASTRA with { IsAlive = false };

    private static BridgeInfo Channel(string name, int messages, TimeSpan lastAgo, params BridgePeer[] peers)
    {
        return new BridgeInfo(name, peers, messages, NOW - lastAgo, "a", false);
    }

    [Fact]
    public void AChannelNobodyJoinedNeverShows()
    {
        var loginFlow = Channel("login-flow", 1, TimeSpan.FromMinutes(24));
        var stateMachine = Channel("state-machine", 4, TimeSpan.FromHours(1.8));

        Assert.False(BridgeRules.IsLive(loginFlow, null, NOW));
        Assert.False(BridgeRules.IsLive(loginFlow, "login-flow", NOW));
        Assert.False(BridgeRules.IsLive(stateMachine, null, NOW));
    }

    [Fact]
    public void AJoinedChannelShowsWhileItIsInUseAndThenClearsItself()
    {
        var justUsed = Channel("search-bar", 38, TimeSpan.FromMinutes(3), ASTRA);
        var wentQuiet = Channel("search-bar", 38, TimeSpan.FromHours(1.2), ASTRA);
        var atTheLimit = Channel("search-bar", 38, BridgeRules.QUIET_AFTER, ASTRA);

        Assert.True(BridgeRules.IsLive(justUsed, null, NOW));
        Assert.False(BridgeRules.IsLive(wentQuiet, null, NOW));
        Assert.False(BridgeRules.IsLive(atTheLimit, null, NOW));
    }

    [Fact]
    public void AChannelWhosePeerHasGoneClearsAtOnceEvenWhileWaitedOn()
    {
        var docsSite = Channel("docs-site", 5, TimeSpan.FromMinutes(2), ASTRA_GONE);

        Assert.False(BridgeRules.IsLive(docsSite, null, NOW));
        Assert.False(BridgeRules.IsLive(docsSite, "docs-site", NOW));
    }

    [Fact]
    public void OneLivePeerIsEnoughOnAChannelOfSeveral()
    {
        var bridge = Channel("test-docs", 9, TimeSpan.FromMinutes(5), ASTRA_GONE, new BridgePeer("Claude", true));

        Assert.True(BridgeRules.IsLive(bridge, null, NOW));
    }

    [Fact]
    public void WaitingOnAChannelByNameKeepsItWhileThePeerIsThereHoweverOld()
    {
        var bridge = Channel("parser-pull", 9, TimeSpan.FromHours(30), ASTRA);

        Assert.True(BridgeRules.IsLive(bridge, "parser-pull", NOW));
    }

    [Fact]
    public void WaitingOnAnotherChannelOrTheBareInboxKeepsNothingAlive()
    {
        var quiet = Channel("parser-pull", 9, TimeSpan.FromHours(3), ASTRA);

        Assert.False(BridgeRules.IsLive(quiet, BridgeRules.ANY_CHANNEL, NOW));
        Assert.False(BridgeRules.IsLive(quiet, "test-docs", NOW));
    }

    [Fact]
    public void AJoinedChannelWithNoMessagesShowsOnlyWhileWaitedOn()
    {
        var bridge = new BridgeInfo("test-docs", [ASTRA], 0, null, null, false);

        Assert.False(BridgeRules.IsLive(bridge, null, NOW));
        Assert.True(BridgeRules.IsLive(bridge, "test-docs", NOW));
    }

    [Fact]
    public void TwoChannelsWithOneAstraShowTheNewestFirstSoTheCardCountsTheOther()
    {
        var loginFlow = Channel("login-flow", 3, TimeSpan.FromMinutes(2), ASTRA);
        var stateMachine = Channel("state-machine", 4, TimeSpan.FromMinutes(20), ASTRA);
        var waitedOn = Channel("test-docs", 9, TimeSpan.FromMinutes(40), ASTRA) with { IsListening = true };
        var nobodyJoined = Channel("export-csv", 1, TimeSpan.FromMinutes(1));
        var peerGone = Channel("docs-site", 5, TimeSpan.FromMinutes(1), ASTRA_GONE);

        var shown = BridgeRules.OnCard([stateMachine, nobodyJoined, waitedOn, peerGone, loginFlow], null, NOW);

        Assert.Equal(["login-flow", "state-machine", "test-docs"], shown.Select(b => b.Channel).ToArray());
    }

    [Theory]
    [InlineData("agent:astra-login-flow", null, null, "agent astra-login-flow", "Astra")]
    [InlineData("agent:astra-state-machine", "gpt-9-astra", "Run astra-state-machine task", "x", "Astra")]
    [InlineData("codex:606:6000000000000606", "gpt-9-astra", "Run orch inbox command", "codex 606", "Astra")]
    [InlineData("codex:606:6000000000000606", "gpt-9-codex", "Fix the build", "codex 606", "Fix the build")]
    [InlineData("codex:606:6000000000000606", null, null, "codex 606", "Codex")]
    [InlineData("agent:reviewer", null, null, "agent reviewer", "reviewer")]
    [InlineData("claude:707:6000000000000707", "Opus 9.9", "Rework the export pipeline", "x", "Rework the export pipeline")]
    [InlineData("claude:707:6000000000000707", null, null, "the owner's title", "the owner's title")]
    public void PeersGoByTheNameTheUserKnows(string owner, string? model, string? cardName, string ownerName, string expected)
    {
        Assert.Equal(expected, BridgeRules.PeerName(owner, model, cardName, ownerName));
    }

    [Theory]
    [InlineData("agent:astra-login-flow", AgentKind.Codex)]
    [InlineData("codex:606:6000000000000606", AgentKind.Codex)]
    [InlineData("claude:707:6000000000000707", AgentKind.Claude)]
    [InlineData("agent:reviewer", null)]
    public void OwnersMatchOnlyTheCardsTheyCanBe(string owner, AgentKind? kind)
    {
        Assert.Equal(kind, BridgeRules.OwnerKind(owner));
    }
}

public sealed class BridgeChannelTests
{
    [Fact]
    public void ChannelsAreFoundInInboxAndMsgCommands()
    {
        var command = "text(await tools.exec_command({cmd:'Tools/Orchestrator/orch.cmd inbox parser-pull --wait 540'})); Tools/Orchestrator/orch.cmd msg --to test-docs \"x\"; orch.cmd msg --to claude:1:2 \"y\"";

        Assert.Equal(["parser-pull", "test-docs"], BridgeRules.MentionedChannels(command).ToArray());
    }
}
