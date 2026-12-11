using AgentManager.Core;
using AgentManager.Core.Antigravity;
using AgentManager.Core.Chat;
using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

/// <summary>
/// Neon (Google's Antigravity CLI, <c>agy</c>) cards from its transcript lines. The fixtures are reconstructions of the documented
/// record shape, not recordings (<c>Fixtures/Antigravity/README.md</c>): replace them with a real transcript's tail once one exists.
/// </summary>
public sealed class AntigravityTests : IDisposable
{
    private const string ID = "0f4b6a52-1c2d-4e3f-8a9b-0c1d2e3f4a5b";

    private const string OTHER_ID = "7a1e9c33-5b6d-4f70-8e21-a3b4c5d6e7f8";

    private static readonly DateTimeOffset AFTER = new(2026, 12, 11, 10, 5, 0, TimeSpan.Zero);

    private readonly string dir = Path.Combine(Path.GetTempPath(), "am-agy-" + Guid.NewGuid().ToString("N"));

    public AntigravityTests()
    {
        Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        Directory.Delete(dir, true);
    }

    private static string Fixture(string name)
    {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Antigravity", name));
    }

    private string Transcript(string content)
    {
        var path = Path.Combine(dir, "transcript.jsonl");
        File.WriteAllText(path, content);
        return path;
    }

    private static void Read(AntigravityConversation conversation)
    {
        foreach (var line in conversation.Reader.ReadNewLines())
        {
            AntigravityLines.Apply(line, conversation, null, key => key, AFTER);
        }
    }

    private AntigravityConversation Replay(string fixture)
    {
        var conversation = new AntigravityConversation(ID, Transcript(Fixture(fixture))) { IsAlive = true };
        Read(conversation);
        return conversation;
    }

    private static AgentSnapshot Card(AntigravityConversation conversation)
    {
        return AntigravitySource.Snapshot(conversation, "neon", [], AFTER);
    }

    [Fact]
    public void AnAnsweredTurnIsFinishedWithItsModelEffortAndTokens()
    {
        var card = Card(Replay("finished.jsonl"));

        Assert.Equal(AgentKind.Antigravity, card.Kind);
        Assert.Equal("agy:" + ID, card.Key);
        Assert.Equal(AgentState.Finished, StateClassifier.Classify(card, null).State);
        Assert.Equal("Gemini 9 Neon", card.Model);
        Assert.Equal("high", card.Effort);
        Assert.Equal("Run the unit tests and tell me if anything fails.", card.Title);
        Assert.Equal("All 412 tests pass; nothing fails.", card.LastText);
        Assert.Equal(5200 + 12000 + 180 + 300 + 17200 + 60, card.Tokens.Total);
        Assert.Contains(card.RecentTools, tool => tool.Name == "run_command" && tool.Detail.Contains("dotnet test", StringComparison.Ordinal));
        Assert.EndsWith(" --conversation=" + ID, card.ResumeCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningStepIsWorking()
    {
        var card = Card(Replay("working.jsonl"));

        Assert.Equal(AgentState.Working, StateClassifier.Classify(card, null).State);
        Assert.Equal("view_file", card.CurrentTool?.Name);
    }

    [Fact]
    public void AWaitingCommandNeedsTheUser()
    {
        var card = Card(Replay("approval.jsonl"));

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(card, null).State);
        Assert.Equal("question", card.WaitingFor);
    }

    [Fact]
    public void AnApprovedCommandThatRunsAgainIsWorking()
    {
        var conversation = Replay("approval.jsonl");
        File.AppendAllText(conversation.Reader.Path, """{"step_index":2,"source":"SYSTEM","type":"RUN_COMMAND","status":"RUNNING","created_at":"2026-12-11T10:00:20Z"}""" + "\n");
        Read(conversation);

        var card = Card(conversation);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(card, null).State);
        Assert.Null(card.WaitingFor);
    }

    [Fact]
    public void AQuestionNeedsTheUserAndSaysWhat()
    {
        var card = Card(Replay("question.jsonl"));

        Assert.Equal(AgentState.NeedsInput, StateClassifier.Classify(card, null).State);
        Assert.Contains("publish the release", card.QuestionText, StringComparison.Ordinal);
    }

    [Fact]
    public void AClosedConversationIsClosedWhateverItsTurn()
    {
        var conversation = Replay("working.jsonl");
        conversation.IsAlive = false;

        Assert.Equal(AgentState.Closed, StateClassifier.Classify(Card(conversation), null).State);
    }

    [Fact]
    public void ACompactedRewriteIsReadAgainWithoutCountingAStepTwice()
    {
        var conversation = Replay("finished.jsonl");
        var tokens = Card(conversation).Tokens.Total;
        var compacted = string.Join('\n', Fixture("finished.jsonl").Split('\n').Select(line => line.Replace("\"thinking\":\"I should run dotnet test.\",", "", StringComparison.Ordinal)
            .Replace("Created At: 2026-12-11T10:00:04Z\\nCompleted At: 2026-12-11T10:00:40Z\\n", "", StringComparison.Ordinal)));
        File.WriteAllText(conversation.Reader.Path, compacted.TrimEnd() + "\n"
            + """{"step_index":4,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":"2026-12-11T10:02:00Z","content":"<USER_REQUEST>\nNow run the slow ones too.\n</USER_REQUEST>"}""" + "\n");

        Assert.True(conversation.Reader.HasNewData());
        Read(conversation);

        var card = Card(conversation);
        Assert.Equal(tokens, card.Tokens.Total);
        Assert.Equal("Now run the slow ones too.", card.Title);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(card, null).State);
    }

    [Fact]
    public void ASubagentConversationNamesItsParent()
    {
        var conversation = new AntigravityConversation(OTHER_ID, Transcript(
            $$"""{"step_index":0,"source":"SYSTEM","type":"CORTEX_STEP_TYPE_SYSTEM_MESSAGE","status":"CORTEX_STEP_STATUS_DONE","content":"You are a subagent. sender={{ID.ToUpperInvariant()}}"}""" + "\n"));
        Read(conversation);

        Assert.True(conversation.IsSubagent);
        Assert.Equal(ID, conversation.ParentId);
    }

    [Fact]
    public void TheLinesThirdPartyReadersQuoteMakeACard()
    {
        var conversation = new AntigravityConversation(ID, Transcript("""
            {"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"What is Google Cloud Run?"}
            {"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","content":"Cloud Run is a managed compute platform."}

            """)) { IsAlive = true };
        Read(conversation);

        var card = Card(conversation);
        Assert.Equal("What is Google Cloud Run?", card.Title);
        Assert.Equal("Cloud Run is a managed compute platform.", card.LastText);
        Assert.Equal(AgentState.Finished, StateClassifier.Classify(card, null).State);
        Assert.Equal(2, conversation.LinesUsed);
    }

    [Fact]
    public void StepsWithNoIndexAreEachRead()
    {
        var conversation = new AntigravityConversation(ID, Transcript("""
            {"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"first"}
            {"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","content":"answered"}

            """)) { IsAlive = true };
        Read(conversation);

        var card = Card(conversation);
        Assert.Equal("first", card.Title);
        Assert.Equal("answered", card.LastText);
    }

    [Fact]
    public void OtherShapesOfTheSameFieldsAreStillRead()
    {
        var conversation = new AntigravityConversation(ID, Transcript("""
            {"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":1765447200,"content":[{"text":"<USER_REQUEST>list the files</USER_REQUEST>"}]}
            {"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":1765447201000,"tool_calls":[{"name":"run_command","args":"{\"CommandLine\":\"dir\"}"}]}
            {"step_index":2,"source":"SYSTEM","type":"RUN_COMMAND","status":"RUNNING","created_at":"not a time"}
            [1,2,3]
            {"step_index":"three","type":7,"status":null,"tool_calls":"none"}

            """)) { IsAlive = true };
        Read(conversation);

        var card = Card(conversation);
        Assert.Equal("list the files", card.Title);
        Assert.Equal(new DateTimeOffset(2025, 12, 11, 10, 0, 0, TimeSpan.Zero), card.LastPromptAt);
        Assert.Equal("run_command", card.CurrentTool?.Name);
        Assert.Contains("dir", card.CurrentTool?.Detail, StringComparison.Ordinal);
        Assert.Equal(AgentState.Working, StateClassifier.Classify(card, null).State);
    }

    [Fact]
    public void ASubagentCallIsAMessageInTheChat()
    {
        var conversation = new AntigravityConversation(ID, Transcript("""
            {"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"review it"}
            {"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-12-11T10:00:02Z","tool_calls":[{"name":"invoke_subagent","args":{"Task":"Read Delivery.cs and list every refusal."}}]}

            """));
        var chat = new ChatLog();
        foreach (var line in conversation.Reader.ReadNewLines())
        {
            AntigravityLines.Apply(line, conversation, chat, key => key == "agy:" + ID ? "neon reviewer" : key, AFTER);
        }

        var message = Assert.Single(chat.Snapshot());
        Assert.Equal(ChatChannel.Subagent, message.Channel);
        Assert.Equal("neon reviewer", message.From);
        Assert.Equal("agy:" + ID, message.FromKey);
        Assert.Equal("Read Delivery.cs and list every refusal.", message.Text);
    }

    [Fact]
    public void ADeletedConversationLeavesAndTheOthersCarryOn()
    {
        var folder = Path.Combine(dir, "agy");
        foreach (var id in new[] { ID, OTHER_ID })
        {
            var logs = Path.Combine(folder, "brain", id, ".system_generated", "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "transcript.jsonl"), Fixture("finished.jsonl"));
        }

        var source = new AntigravitySource(folder);
        var store = ManagerStore.InMemory();
        var chat = new ChatLog();
        source.Poll(ProcessTable.Empty, chat, store, key => key, DateTimeOffset.Now);
        Assert.Equal(2, source.Snapshots(DateTimeOffset.Now).Count());

        Directory.Delete(Path.Combine(folder, "brain", ID), true);
        source.Poll(ProcessTable.Empty, chat, store, key => key, DateTimeOffset.Now);

        Assert.Equal("agy:" + OTHER_ID, Assert.Single(source.Snapshots(DateTimeOffset.Now)).Key);
    }

    [Fact]
    public void ASubagentConversationIsATabOnItsParentsCardNotACard()
    {
        var folder = Path.Combine(dir, "agy");
        void Write(string id, string content)
        {
            var logs = Path.Combine(folder, "brain", id, ".system_generated", "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "transcript.jsonl"), content);
        }

        Write(ID, Fixture("finished.jsonl"));
        Write(OTHER_ID, $$"""
            {"step_index":0,"source":"SYSTEM","type":"SYSTEM_MESSAGE","status":"DONE","content":"sender={{ID}}"}
            {"step_index":1,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"<USER_REQUEST>List every refusal in Delivery.cs.</USER_REQUEST>"}
            {"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","input_tokens":900,"output_tokens":100,"content":"Three refusals."}

            """);
        var source = new AntigravitySource(folder);
        source.Poll(ProcessTable.Empty, new ChatLog(), ManagerStore.InMemory(), key => key, DateTimeOffset.Now);

        var card = Assert.Single(source.Snapshots(DateTimeOffset.Now));
        Assert.Equal("agy:" + ID, card.Key);
        var tab = Assert.Single(card.Subagents);
        Assert.Equal("List every refusal in Delivery.cs.", tab.Description);
        Assert.Equal("Three refusals.", tab.LastText);
        Assert.Equal(1000, tab.Tokens);
        Assert.Equal(1000, card.SubagentTokens);
    }

    [Theory]
    [InlineData("C:\\agy\\agy.exe --effort medium -i \"probe interactive prompt\"", "probe interactive prompt")]
    [InlineData("agy --prompt-interactive=hello", "hello")]
    [InlineData("agy -i \"say \\\"hi\\\" back\"", "say \"hi\" back")]
    [InlineData("agy --effort medium", null)]
    [InlineData("agy -it", null)]
    public void AWindowsOpeningPromptIsReadFromItsCommandLine(string commandLine, string? prompt)
    {
        Assert.Equal(prompt, AntigravityWindows.InitialPromptOf(commandLine));
    }

    [Fact]
    public void APromptAgyWroteNoTranscriptForIsRedNeverFinished()
    {
        var conversation = new AntigravityConversation(ID, Path.Combine(dir, "missing.jsonl")) { IsAlive = true, Pid = 100, LastWrite = AFTER };
        conversation.HistoryPrompts.Add((AFTER, "hello"));

        var verdict = StateClassifier.Classify(AntigravitySource.Snapshot(conversation, "neon", [], AFTER.AddMinutes(1)), null);

        Assert.Equal(AgentState.NeedsInput, verdict.State);
        Assert.Contains("no transcript", verdict.Reason);
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(AntigravitySource.Snapshot(conversation, "neon", [], AFTER.AddMinutes(1)), AFTER.AddMinutes(2)).State);
        conversation.HistoryPrompts.Clear();
        Assert.Equal(AgentState.Idle, StateClassifier.Classify(AntigravitySource.Snapshot(conversation, "neon", [], AFTER.AddMinutes(1)), null).State);
    }

    [Fact]
    public void AWindowThatOnlyRanACommandIsTakenOverByItsConversation()
    {
        var start = AFTER.AddMinutes(-1);
        var window = new AgyWindow(100, null, start);
        var renamed = new AntigravityConversation(ID, Path.Combine(dir, "missing.jsonl")) { FileCreatedAt = start.AddSeconds(5) };
        var takenOver = new List<(string ConversationId, AgyWindow Window)>();

        Assert.Equal(start.AddSeconds(5), renamed.BeganAt);
        AntigravityWindows.FindEmptyWindows([window], [new AgyOpened(ID, renamed.BeganAt, 100, true)], new HashSet<(int Pid, DateTimeOffset Start)>(), [window], takenOver);

        Assert.Equal((ID, window), Assert.Single(takenOver));
    }

    [Fact]
    public void AConversationOnAWindowOpenedWithAPromptStartsWithThatPrompt()
    {
        var conversation = new AntigravityConversation(ID, Path.Combine(dir, "missing.jsonl")) { InitialPrompt = "MASTER AGENT start: read it", IsAlive = true, Pid = 100 };
        conversation.HistoryPrompts.Add((AFTER, "test"));

        var card = AntigravitySource.Snapshot(conversation, "neon", [], AFTER);

        Assert.Equal(["MASTER AGENT start: read it", "test"], card.Prompts.Select(p => p.Text));
        Assert.Equal([0, 1], card.Prompts.Select(p => p.Number));
        Assert.Equal("test", card.Title);
    }

    [Fact]
    public void AConversationAWindowOpenedBeforeAnyTranscriptIsACardFromItsDatabaseHistoryAndName()
    {
        var folder = Path.Combine(dir, "agy");
        Directory.CreateDirectory(Path.Combine(folder, "conversations"));
        Directory.CreateDirectory(Path.Combine(folder, "annotations"));
        File.WriteAllBytes(Path.Combine(folder, "conversations", ID + ".db"), [0]);
        File.WriteAllText(Path.Combine(folder, "annotations", ID + ".pbtxt"), "title:\"Probe Rename\"");
        File.WriteAllText(Path.Combine(folder, "history.jsonl"), $$"""
            {"display":"/rename Probe Rename","timestamp":1800000000000,"workspace":"C:\\work","conversationId":"{{ID}}","type":"slash_command"}
            {"display":"hello from agent manager","timestamp":1800000204000,"workspace":"C:\\work","conversationId":"{{ID}}"}

            """);
        var source = new AntigravitySource(folder);
        source.Poll(ProcessTable.Empty, new ChatLog(), ManagerStore.InMemory(), key => key, DateTimeOffset.Now);

        var card = Assert.Single(source.Snapshots(DateTimeOffset.Now));
        Assert.Equal(("Probe Rename", "C:\\work", "hello from agent manager"), (card.Name, card.Cwd, card.Title));
        Assert.Equal(["hello from agent manager"], card.Prompts.Select(p => p.Text));
        Assert.True(source.HasConversation(ID.ToUpperInvariant()));

        File.Delete(Path.Combine(folder, "conversations", ID + ".db"));
        source.Poll(ProcessTable.Empty, new ChatLog(), ManagerStore.InMemory(), key => key, DateTimeOffset.Now);
        Assert.Empty(source.Snapshots(DateTimeOffset.Now));
    }

    [Theory]
    [InlineData("C:\\Users\\me\\AppData\\Local\\agy\\bin\\agy.exe", true)]
    [InlineData("\"C:\\Program Files\\agy\\agy.exe\" --effort medium -i \"MASTER AGENT start: read it\"", true)]
    [InlineData("agy --prompt-interactive \"hi\"", true)]
    [InlineData("agy --conversation=" + ID, true)]
    [InlineData("agy usage --json", false)]
    [InlineData("\"C:\\Program Files\\agy\\agy.exe\" acp", false)]
    [InlineData("agy conversations list", false)]
    [InlineData("agy login --status", false)]
    [InlineData("agy -p \"one shot\"", false)]
    [InlineData("agy --print=hello", false)]
    [InlineData("agy --prompt hello", false)]
    [InlineData("agy --help", false)]
    public void OnlyASessionWindowIsAWindow(string commandLine, bool isInteractive)
    {
        Assert.Equal(isInteractive, AntigravityWindows.IsInteractive(commandLine));
    }

    [Theory]
    [InlineData("agy --server", true)]
    [InlineData("\"C:\\agy\\agy.exe\" --server --port=4100", true)]
    [InlineData("agy.exe cli-daemon", true)]
    [InlineData("agy --conversation=" + ID, false)]
    [InlineData("agy", false)]
    [InlineData(null, false)]
    public void ASharedServerIsNeverAWindow(string? commandLine, bool isServer)
    {
        Assert.Equal(isServer, AntigravityWindows.IsServer(commandLine));
    }

    [Theory]
    [InlineData("agy.exe --conversation=" + ID, ID)]
    [InlineData("\"C:\\Users\\me\\AppData\\Local\\agy\\bin\\agy.exe\" --conversation " + ID, ID)]
    [InlineData("agy -r " + ID, ID)]
    [InlineData("agy --resume=" + ID, ID)]
    [InlineData("agy -c " + ID, null)]
    [InlineData("agy --continue", null)]
    [InlineData("agy --server", null)]
    [InlineData("agy --cwd=" + ID, null)]
    public void AWindowsCommandLineNamesTheConversationItResumes(string commandLine, string? expected)
    {
        Assert.Equal(expected, AntigravityWindows.ConversationOf(commandLine));
    }

    [Fact]
    public void AWindowIsGivenOnlyOnEvidenceThatNamesIt()
    {
        var windows = new List<AgyWindow> { new(100, null), new(200, null), new(300, OTHER_ID) };
        var candidates = new List<AgyCandidate> { new(ID, AFTER.AddMinutes(-1), true), new(OTHER_ID, AFTER.AddHours(-2), false) };
        var holders = new Dictionary<string, IReadOnlyList<int>> { [ID] = [100] };
        var placements = AntigravityWindows.Place(candidates, windows, holders, new Dictionary<string, IReadOnlyList<int>>(), AFTER);

        Assert.Equal(100, placements[ID].Pid);
        Assert.Equal(300, placements[OTHER_ID].Pid);
    }

    [Fact]
    public void AProcessHoldingSeveralConversationsIsNeverGivenAsTheirWindow()
    {
        var windows = new List<AgyWindow> { new(100, null) };
        var candidates = new List<AgyCandidate> { new(ID, AFTER.AddMinutes(-1), true), new(OTHER_ID, AFTER.AddMinutes(-1), false) };
        var holders = new Dictionary<string, IReadOnlyList<int>> { [ID] = [100], [OTHER_ID] = [100] };
        var placements = AntigravityWindows.Place(candidates, windows, holders, new Dictionary<string, IReadOnlyList<int>>(), AFTER);

        Assert.All(placements.Values, placement => Assert.True(placement.IsAlive));
        Assert.All(placements.Values, placement => Assert.Null(placement.Pid));
    }

    [Fact]
    public void WithNoEvidenceARecentConversationIsAliveWithNoWindowAndAnOldOneIsClosed()
    {
        var candidates = new List<AgyCandidate> { new(ID, AFTER.AddMinutes(-5), false), new(OTHER_ID, AFTER.AddHours(-1), false) };
        var none = new Dictionary<string, IReadOnlyList<int>>();

        var running = AntigravityWindows.Place(candidates, [new AgyWindow(100, null)], none, none, AFTER);
        Assert.True(running[ID].IsAlive);
        Assert.Null(running[ID].Pid);
        Assert.False(running[OTHER_ID].IsAlive);

        var noWindow = AntigravityWindows.Place(candidates, [], none, none, AFTER);
        Assert.All(noWindow.Values, placement => Assert.False(placement.IsAlive));
    }

    [Fact]
    public void ATurnLeftOpenLongAfterItsLastWriteIsClosed()
    {
        var none = new Dictionary<string, IReadOnlyList<int>>();
        var candidates = new List<AgyCandidate> { new(ID, AFTER.AddHours(-1), true), new(OTHER_ID, AFTER - AntigravityWindows.STALE_TURN - TimeSpan.FromMinutes(1), true) };
        var placements = AntigravityWindows.Place(candidates, [new AgyWindow(100, null)], none, none, AFTER);

        Assert.True(placements[ID].IsAlive);
        Assert.False(placements[OTHER_ID].IsAlive);
    }

    [Fact]
    public void AWindowNothingWasTypedIntoIsAnEmptyCardUntilItsConversationTakesItsPlace()
    {
        var start = AFTER.AddMinutes(-10);
        var window = new AgyWindow(100, null, start);
        var had = new HashSet<(int Pid, DateTimeOffset Start)>();
        var takenOver = new List<(string ConversationId, AgyWindow Window)>();
        var older = new AgyOpened(OTHER_ID, start.AddHours(-1), null, true);

        var empty = AntigravityWindows.FindEmptyWindows([window], [older], had, [], takenOver);
        Assert.Equal([window], empty);

        var mine = new AgyOpened(ID, start.AddMinutes(1), null, true);
        Assert.Empty(AntigravityWindows.FindEmptyWindows([window], [older, mine], had, empty, takenOver));
        Assert.Empty(takenOver);

        var placed = mine with { Pid = 100 };
        Assert.Empty(AntigravityWindows.FindEmptyWindows([window], [older, placed], had, empty, takenOver));
        Assert.Equal((ID, window), Assert.Single(takenOver));

        Assert.Empty(AntigravityWindows.FindEmptyWindows([window], [older, placed with { IsAlive = false }], had, [], []));
    }

    [Fact]
    public void AWindowThatResumesAConversationIsNeverEmpty()
    {
        var window = new AgyWindow(100, ID, AFTER.AddMinutes(-1));

        Assert.Empty(AntigravityWindows.FindEmptyWindows([window], [], new HashSet<(int Pid, DateTimeOffset Start)>(), [], []));
    }

    [Fact]
    public void APresenceFileGivesItsConversationAndPid()
    {
        Assert.Equal((ID, 4242), AntigravityWindows.ReadPresence(ID + ".json", """{"pid":4242}"""));
        Assert.Equal((ID, 4242), AntigravityWindows.ReadPresence("presence-1", $$"""{"conversationId":"{{ID}}","processId":4242}"""));
        Assert.Equal((ID, 77), AntigravityWindows.ReadPresence(ID, "77"));
        Assert.Equal((null, null), AntigravityWindows.ReadPresence("presence-1", "\u0008binary"));
    }

    [Fact]
    public void AnAnnotationGivesTheNameRenameSet()
    {
        Assert.Equal("Release \"pipeline\"", AntigravitySource.ReadAnnotationName("conversation_id: \"x\"\ntitle: \"Release \\\"pipeline\\\"\"\n"));
        Assert.Null(AntigravitySource.ReadAnnotationName("starred: true\n"));
    }

    private const string RULE = "────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────";

    /// <summary>The bottom of a real agy 1.5.29 window (read off its console), its box holding <paramref name="box"/>.</summary>
    private static ConsoleScreen AgyScreen(string box, int caret)
    {
        string[] rows =
        [
            "      ▄▀▀▄        Antigravity CLI 1.5.29",
            "     Type a message, or / for commands.",
            "",
            " ┃ Auto is now the default agent mode",
            " ┃ Press Shift+Tab to switch agent modes, or change Agent Mode in /config.",
            " ┃ esc to dismiss",
            RULE,
            "> " + box,
            RULE,
            "? for shortcuts                                                                          auto · Gemini 9 Neon · high",
        ];
        return new ConsoleScreen(rows, caret, 7);
    }

    [Fact]
    public void ANeonBoxReadsLikeTheRealWindow()
    {
        Assert.Equal(ComposerState.Empty, Composer.Read(AgentKind.Antigravity, AgyScreen("", 2)).State);
        var draft = Composer.Read(AgentKind.Antigravity, AgyScreen("hello neon draft", 18));
        Assert.Equal((ComposerState.Draft, "hello neon draft", false), (draft.State, draft.Text, draft.HasStash));
        Assert.Equal("/rename Scratch Neon", Composer.Read(AgentKind.Antigravity, AgyScreen("/rename Scratch Neon", 22)).Text);
        Assert.Equal(ComposerState.NotShowing, Composer.Read(AgentKind.Antigravity, new ConsoleScreen(["> hello", ""], 7, 0)).State);
        Assert.Equal(ComposerState.NotShowing, Composer.Read(AgentKind.Antigravity, new ConsoleScreen([RULE, "❯ hello", RULE], 7, 1)).State);
    }

    [Fact]
    public void ANeonWindowIsSentToAndRenamedThroughItsConsole()
    {
        var card = Card(Replay("finished.jsonl")) with { Pid = 100 };

        Assert.Equal(DeliveryRoute.Console, Delivery.Plan(card, false).Route);
        Assert.True(AgentRename.Plan(card).CanType);
        Assert.Contains("Neon cannot set it aside", AgentRename.Blocker(AgentKind.Antigravity, Composer.Read(AgentKind.Antigravity, AgyScreen("half a thought", 16))));
    }
}
