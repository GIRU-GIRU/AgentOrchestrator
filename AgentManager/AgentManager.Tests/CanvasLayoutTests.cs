using AgentManager.Core;
using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Transcripts;

namespace AgentManager.Tests;

public sealed class CanvasLayoutTests
{
    private static CanvasPoint At(double x, double y)
    {
        return new CanvasPoint { X = x, Y = y };
    }

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public void DispatchCategoryIsAvailableBeforeAndAfterTheFirstPrompt(AgentKind kind)
    {
        const string prompt = "Workstream [Sound %26 FX] Assignment fx-1. Read Saved/Orchestration/briefs/fx-1/brief.md";
        var empty = Agent("worker", kind, AgentState.Idle, 0) with { Pid = 123 };
        Assert.Equal("Sound & FX", CanvasLayout.DispatchCategory(empty, _ => "cli.exe \"" + prompt + "\""));
        var recorded = empty with { Prompts = [new PromptLine(DateTimeOffset.Now, prompt, 1)] };
        Assert.Equal("Sound & FX", CanvasLayout.DispatchCategory(recorded, _ => null));
        Assert.Null(CanvasLayout.DispatchCategory(empty, _ => "cli.exe resume other-session"));
        Assert.Null(CanvasLayout.DispatchCategory(recorded with { IsMasterAgent = true }, _ => null));
    }

    [Fact]
    public void SfxGameAgentsGoInTheSfxBox()
    {
        var command = Core.Sfx.SfxGameHandoff.Command("claude", Core.Sfx.SfxGameHandoff.Title("hook up the door creak"), @"C:\data\recordings\handoffs\brief.md");
        var empty = Agent("myproject-1", AgentKind.Claude, AgentState.Idle, 0) with { Pid = 123, IsAlive = true };
        Assert.Equal(CanvasLayout.SFX_CATEGORY, CanvasLayout.DispatchCategory(empty, _ => command));
        var prompt = @"Read the brief at C:\data\recordings\handoffs\brief.md and do what it asks.";
        Assert.Equal(CanvasLayout.SFX_CATEGORY, CanvasLayout.DispatchCategory(empty with { Prompts = [new PromptLine(DateTimeOffset.Now, prompt, 1)] }, _ => null));
        Assert.Equal(CanvasLayout.SFX_CATEGORY, CanvasLayout.DispatchCategory(empty with { Name = "SFX in game: hook up the door creak" }, _ => null));
        Assert.Null(CanvasLayout.DispatchCategory(empty with { Prompts = [new PromptLine(DateTimeOffset.Now, "Read the brief at notes.md", 1)] }, _ => null));
    }

    [Fact]
    public void MarksOfCardsOffTheGridLeaveTheBoxFree()
    {
        var canvas = new CanvasState();
        var first = CanvasLayout.SpotInCategory(canvas, "SFX", false);
        var box = Assert.Single(canvas.Categories);
        canvas.Cards["gone"] = At(first.X, first.Y);
        var spot = CanvasLayout.SpotInCategory(canvas, "SFX", false, new HashSet<string> { "new" });
        Assert.Equal(first, spot);
        Assert.Single(canvas.Categories);
        Assert.True(CanvasLayout.IsInside(box, At(spot.X, spot.Y)));
    }

    [Fact]
    public void WorkstreamsReuseNamedBoxesAndAvoidOtherCards()
    {
        var canvas = new CanvasState();
        canvas.Cards["manual"] = At(0, 0);
        var first = CanvasLayout.SpotInCategory(canvas, "SFX", false);
        canvas.Cards["sound"] = At(first.X, first.Y);
        var second = CanvasLayout.SpotInCategory(canvas, "sfx", false);
        canvas.Cards["music"] = At(second.X, second.Y);
        var box = Assert.Single(canvas.Categories);
        var third = CanvasLayout.SpotInCategory(canvas, "SFX", false);
        canvas.Cards["voice"] = At(third.X, third.Y);
        var render = CanvasLayout.SpotInCategory(canvas, "Frontend", false);
        Assert.Equal(2, canvas.Categories.Count);
        Assert.False(CanvasLayout.IsInside(box, canvas.Cards["manual"]));
        Assert.All(new[] { "sound", "music", "voice" }, key => Assert.True(CanvasLayout.IsInside(box, canvas.Cards[key])));
        Assert.NotEqual(first, second);
        Assert.True(third.Y >= first.Y + CanvasLayout.CARD_HEIGHT);
        Assert.True(CanvasLayout.IsInside(canvas.Categories[1], At(render.X, render.Y)));
        Assert.False(CanvasLayout.IsInside(box, At(render.X, render.Y)));
    }

    private const string ASTRA_JOIN = "Run Tools/Orchestrator/orch.cmd --as astra-cache-layer inbox cache-layer and do what it says. Put --as astra-cache-layer before the command word on every orch.cmd call in this job.";

    private static CanvasState WithBox(string name, double x, double y, double width, double height)
    {
        var canvas = new CanvasState();
        canvas.Categories.Add(new CanvasCategory { Id = name, Name = name, X = x, Y = y, Width = width, Height = height });
        return canvas;
    }

    [Theory]
    [InlineData("codex.exe \"" + ASTRA_JOIN + "\"")]
    [InlineData("codex.exe -m gpt-9.9-astra \"" + ASTRA_JOIN + "\"")]
    [InlineData("codex.exe resume 0199a1b2-c3d4-e5f6-a7b8-c9d0e1f2a3b4 \"" + ASTRA_JOIN + " Carry on.\"")]
    public void ABridgeChannelIsReadFromTheWindowBeforeItsTranscriptExists(string command)
    {
        var empty = Agent("codex:window-1-2", AgentKind.Codex, AgentState.Idle, 0) with { Pid = 123 };

        Assert.Equal("cache-layer", CanvasLayout.BridgeChannel(empty, _ => command));
        var recorded = empty with { Prompts = [new PromptLine(DateTimeOffset.Now, ASTRA_JOIN, 1)], IsAlive = false };
        Assert.Equal("cache-layer", CanvasLayout.BridgeChannel(recorded, _ => null));
        Assert.Null(CanvasLayout.BridgeChannel(empty, _ => "codex.exe \"Run the tests\""));
        Assert.Null(CanvasLayout.BridgeChannel(empty with { Kind = AgentKind.Claude }, _ => command));
        Assert.Null(CanvasLayout.BridgeChannel(empty with { IsMasterAgent = true }, _ => command));
    }

    [Fact]
    public void ABridgeSpawnsInThePartnersBoxNotAnotherOfItsName()
    {
        var canvas = WithBox("Backend", 0, 0, 900, 520);
        canvas.Categories.Add(new CanvasCategory { Id = "other", Name = "Backend", X = 3000, Y = 0, Width = 900, Height = 520 });
        canvas.Cards["claude"] = At(3012, 12);

        var spot = CanvasLayout.SpotForBridge(canvas, "astra", [], ["claude"]);

        Assert.NotNull(spot);
        Assert.True(CanvasLayout.IsInside(canvas.Categories[1], At(spot.Value.X, spot.Value.Y)));
        Assert.False(CanvasLayout.IsInside(canvas.Categories[0], At(spot.Value.X, spot.Value.Y)));
        Assert.NotEqual((3012.0, 12.0), spot.Value);
        Assert.Equal(2, canvas.Categories.Count);
    }

    [Fact]
    public void AFullPartnerBoxGrowsDownAndIsNeverDoubled()
    {
        var canvas = WithBox("Backend", 0, 0, CanvasLayout.CARD_WIDTH + 24, CanvasLayout.CARD_HEIGHT + 24);
        canvas.Cards["claude"] = At(12, 12);

        var spot = CanvasLayout.SpotForBridge(canvas, "astra", [], ["claude"]);

        Assert.NotNull(spot);
        var box = Assert.Single(canvas.Categories);
        Assert.True(CanvasLayout.IsInside(box, At(spot.Value.X, spot.Value.Y)));
        Assert.True(spot.Value.Y >= CanvasLayout.CARD_HEIGHT);
    }

    [Fact]
    public void ABridgeWhosePartnerIsInNoBoxOrDockedOrAbsentSpawnsAsToday()
    {
        var canvas = WithBox("Backend", 0, 0, 900, 520);
        canvas.Cards["loose"] = At(5000, 5000);

        Assert.Null(CanvasLayout.SpotForBridge(canvas, "astra", [], ["loose"]));
        Assert.Null(CanvasLayout.SpotForBridge(canvas, "astra", [], ["docked-master"]));
        Assert.Null(CanvasLayout.SpotForBridge(canvas, "astra", [], []));
        Assert.Null(CanvasLayout.SpotForBridge(canvas, "astra", [], ["astra"]));
        Assert.Single(canvas.Categories);
        Assert.Equal(["loose"], canvas.Cards.Keys);
    }

    [Fact]
    public void ADockedMasterWhoPostedLastIsPassedOverForTheBoxedPartner()
    {
        var canvas = WithBox("Backend", 0, 0, 900, 520);
        canvas.Cards["claude"] = At(12, 12);

        var spot = CanvasLayout.SpotForBridge(canvas, "astra", [], ["docked-master", "claude"]);

        Assert.NotNull(spot);
        Assert.True(CanvasLayout.IsInside(canvas.Categories[0], At(spot.Value.X, spot.Value.Y)));
    }

    [Fact]
    public void AnAgainWindowTakesTheClosedAstrasSpot()
    {
        var canvas = WithBox("Backend", 0, 0, 900, 520);
        canvas.Cards["claude"] = At(12, 12);
        canvas.Cards["old-astra"] = At(7000, 300);

        var spot = CanvasLayout.SpotForBridge(canvas, "new-astra", ["old-astra"], ["claude"]);

        Assert.Equal((7000.0, 300.0), spot);
        Assert.False(canvas.Cards.ContainsKey("old-astra"));
    }

    [Fact]
    public void AnAgainWindowWhoseOldSpotIsCoveredGoesToThePartnersBox()
    {
        var canvas = WithBox("Backend", 0, 0, 900, 520);
        canvas.Cards["claude"] = At(12, 12);
        canvas.Cards["old-astra"] = At(7000, 300);
        canvas.Cards["dragged-there"] = At(7100, 350);

        var spot = CanvasLayout.SpotForBridge(canvas, "new-astra", ["old-astra"], ["claude"]);

        Assert.NotNull(spot);
        Assert.True(CanvasLayout.IsInside(canvas.Categories[0], At(spot.Value.X, spot.Value.Y)));
        Assert.True(canvas.Cards.ContainsKey("old-astra"));
    }

    [Fact]
    public void AResumedAstraKeepsItsOwnSpotWhileItsMarkIsKnown()
    {
        // astra.py --resume reopens the same thread, so the card's key and its stored spot are the ones it had: nothing places it again.
        var canvas = new CanvasState();
        canvas.Cards["codex:thread"] = At(640, 480);

        Assert.Equal(0, ManagerStore.PruneCanvas(canvas, key => key == "codex:thread"));
        Assert.Equal(640, canvas.Cards["codex:thread"].X);
        Assert.True(BridgeRules.LeavesNoClosedCard(AgentKind.Codex, BridgeRules.AstraTitle(ASTRA_JOIN), false));
    }

    [Fact]
    public void PlacementLeavesRoomForTheDockAboveEveryBox()
    {
        // One card's room, full, with another box a short gap below: growing down would put a row under that box's dock.
        var canvas = new CanvasState();
        var sfx = CanvasLayout.NewCategory(canvas.Categories, 0, 0);
        sfx.Name = "SFX";
        sfx.Width = CanvasLayout.CARD_WIDTH + 24;
        sfx.Height = CanvasLayout.CARD_HEIGHT + 24;
        canvas.Categories.Add(sfx);
        canvas.Cards["first"] = At(12, 12);
        var below = CanvasLayout.NewCategory(canvas.Categories, 0, 2 * sfx.Height + 40);
        canvas.Categories.Add(below);

        var spot = CanvasLayout.SpotInCategory(canvas, "SFX", false);

        Assert.Equal(CanvasLayout.CARD_HEIGHT + 24, sfx.Height);
        var added = Assert.Single(canvas.Categories, box => box != sfx && box != below);
        Assert.True(CanvasLayout.IsInside(added, At(spot.X, spot.Y)));
        foreach (var other in new[] { sfx, below })
        {
            var isApart = added.X + added.Width <= other.X || other.X + other.Width <= added.X
                || added.Y + added.Height <= other.Y - 96 || other.Y + other.Height <= added.Y - 96;
            Assert.True(isApart, $"the new box or its dock overlaps {other.Name} or its dock");
        }
    }

    [Fact]
    public void AnEmptyCanvasPutsTheFirstCardAtTheStart()
    {
        Assert.Equal((10.0, 20.0), CanvasLayout.FreeSpot([], 10, 20, 4));
    }

    [Fact]
    public void ACardTakesTheNextColumnWhenTheFirstIsFull()
    {
        var (x, y) = CanvasLayout.FreeSpot([At(0, 0)], 0, 0, 4);

        Assert.True(x >= CanvasLayout.CARD_WIDTH);
        Assert.Equal(0, y);
    }

    [Fact]
    public void AFullRowMovesToTheNext()
    {
        var (x, y) = CanvasLayout.FreeSpot([At(0, 0)], 0, 0, 1);

        Assert.Equal(0, x);
        Assert.True(y >= CanvasLayout.CARD_HEIGHT);
    }

    [Fact]
    public void ACardDraggedAwayFreesItsSpot()
    {
        Assert.Equal((0.0, 0.0), CanvasLayout.FreeSpot([At(5000, 5000)], 0, 0, 4));
    }

    [Fact]
    public void ANewCardStartsInsideTheView()
    {
        var canvas = new CanvasState { HasView = true, PanX = -2000, PanY = -1000, Zoom = 0.5, ViewWidth = 1600, ViewHeight = 900 };

        var (x, y) = CanvasLayout.SpotForNewCard(canvas, hasDock: true);

        Assert.InRange(x, 4000, 4000 + 1600 / 0.5);
        Assert.InRange(y, 2000, 2000 + 900 / 0.5);
    }

    [Fact]
    public void BeforeAnyViewCardsLayOutFromTheOrigin()
    {
        Assert.Equal((0.0, 0.0), CanvasLayout.SpotForNewCard(new CanvasState(), hasDock: true));
    }

    [Fact]
    public void EachBoxTakesAnUnusedColourUntilTheyRunOut()
    {
        var categories = new List<CanvasCategory>();
        foreach (var _ in CanvasLayout.COLOURS)
        {
            categories.Add(CanvasLayout.NewCategory(categories, 0, 0));
        }

        Assert.Equal(CanvasLayout.COLOURS.Count, categories.Select(c => c.Colour).Distinct().Count());
        Assert.Equal(CanvasLayout.COLOURS[0], CanvasLayout.NextColour(categories));
    }

    [Theory]
    [InlineData("  my   box \n", "old", "my box")]
    [InlineData("", "old", "old")]
    [InlineData("   ", "old", "old")]
    [InlineData(null, "old", "old")]
    public void ACategoryNameIsOneTrimmedLineAndEmptyKeepsTheOldOne(string? typed, string current, string expected)
    {
        Assert.Equal(expected, CanvasLayout.CleanCategoryName(typed, current));
    }

    private static readonly Dictionary<string, CanvasPoint> PLUS = new()
    {
        ["middle"] = At(1000, 1000),
        ["right"] = At(1500, 1000),
        ["left"] = At(500, 1000),
        ["up"] = At(1000, 500),
        ["down"] = At(1000, 1500),
        ["far-right-off-axis"] = At(1300, 1900),
    };

    [Theory]
    [InlineData(CanvasDirection.Right, "right")]
    [InlineData(CanvasDirection.Left, "left")]
    [InlineData(CanvasDirection.Up, "up")]
    [InlineData(CanvasDirection.Down, "down")]
    public void AnArrowGoesToTheCardStraightAhead(CanvasDirection direction, string expected)
    {
        Assert.Equal(expected, CanvasLayout.Nearest("middle", direction, PLUS));
    }

    [Fact]
    public void AnArrowAtTheEdgeStaysPut()
    {
        Assert.Null(CanvasLayout.Nearest("up", CanvasDirection.Up, PLUS));
    }

    [Fact]
    public void ACardMissingFromTheCanvasHasNoNeighbours()
    {
        Assert.Null(CanvasLayout.Nearest("gone", CanvasDirection.Right, PLUS));
    }

    [Fact]
    public void ArrowsStartFromTheTopLeftCard()
    {
        Assert.Equal("up", CanvasLayout.First(new Dictionary<string, CanvasPoint> { ["down"] = At(100, 900), ["up"] = At(100, 10) }));
    }

    [Fact]
    public void ACardWhoseWindowMovedOnKeepsItsSpotThroughTheStore()
    {
        var canvas = new CanvasState();
        canvas.Cards["old"] = At(70, 80);

        AgentHub.CarryCanvasPosition(canvas, "new", "old");

        Assert.False(canvas.Cards.ContainsKey("old"));
        Assert.Equal(70, canvas.Cards["new"].X);
        Assert.Equal(80, canvas.Cards["new"].Y);
    }

    private static readonly DateTimeOffset NOW = new(2026, 11, 9, 21, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.5)]
    public void ACardNobodyPlacedStartsRightOfTheDockAtAnyZoom(double zoom)
    {
        var canvas = new CanvasState { HasView = true, Zoom = zoom, ViewWidth = 1600, ViewHeight = 900 };

        var (x, _) = CanvasLayout.SpotForNewCard(canvas, hasDock: true);

        Assert.True(x * zoom >= CanvasLayout.DOCK_WIDTH);
    }

    [Fact]
    public void WithTheMasterAgentClosedTheCornerIsFree()
    {
        var canvas = new CanvasState { HasView = true, Zoom = 1, ViewWidth = 1600, ViewHeight = 900 };

        Assert.Equal((40.0, 40.0), CanvasLayout.SpotForNewCard(canvas, hasDock: false));
    }

    [Fact]
    public void WhenOnlyTheDockFitsANewCardStillFindsASpot()
    {
        var canvas = new CanvasState { HasView = true, Zoom = 1, ViewWidth = 300, ViewHeight = 900 };

        var (x, y) = CanvasLayout.SpotForNewCard(canvas, hasDock: true);

        Assert.True(x >= CanvasLayout.DOCK_WIDTH);
        Assert.Equal(40.0, y);
    }

    [Fact]
    public void TheMasterAgentLeavesTheCanvasSoNoBoxCountsHim()
    {
        var canvas = Boxed("master", "other");
        var master = Agent("master", AgentKind.Claude, AgentState.Working, 10) with { IsMasterAgent = true, Pinned = true };
        var other = Agent("other", AgentKind.Claude, AgentState.Working, 10);

        Assert.True(CanvasLayout.LiftDocked(canvas, [master, other]));

        Assert.False(canvas.Cards.ContainsKey("master"));
        Assert.Equal(1, CanvasLayout.StatsOf(canvas.Categories[0], canvas.Cards, [master, other]).Agents);
        Assert.False(CanvasLayout.LiftDocked(canvas, [master, other]));
    }

    [Fact]
    public void UnpinnedTheMasterAgentIsACardOnTheCanvas()
    {
        var canvas = Boxed("master");
        var master = Agent("master", AgentKind.Codex, AgentState.Working, 10) with { IsMasterAgent = true, Pinned = false };

        Assert.False(CanvasLayout.IsDocked(master));
        Assert.False(CanvasLayout.LiftDocked(canvas, [master]));
        Assert.Equal(1, CanvasLayout.StatsOf(canvas.Categories[0], canvas.Cards, [master]).Agents);
        Assert.False(CanvasLayout.IsDocked(Agent("pinned", AgentKind.Claude, AgentState.Working, 10) with { Pinned = true }));
    }

    [Fact]
    public void DockingHimKeepsHisSpotForWhenHeIsUndocked()
    {
        var canvas = Boxed("master");
        var at = canvas.Cards["master"];
        var docked = Agent("master", AgentKind.Claude, AgentState.Working, 10) with { IsMasterAgent = true, Pinned = true };

        Assert.True(CanvasLayout.LiftDocked(canvas, [docked]));

        var back = CanvasLayout.TakeParked(canvas, "master");
        Assert.NotNull(back);
        Assert.Equal(at.X, back.X);
        Assert.Equal(at.Y, back.Y);
        Assert.Null(CanvasLayout.TakeParked(canvas, "master"));
    }

    [Fact]
    public void TheDockIsAtTheCornerOfTheViewForTheArrowKeys()
    {
        var at = CanvasLayout.DockedAt(new CanvasBoard(new Dictionary<string, CanvasPoint>(), [], true, -200, -100, 0.5));

        Assert.Equal(400, at.X);
        Assert.Equal(200, at.Y);
    }

    [Fact]
    public void ACardDocksItsRunningSubagentsFirstAndKeepsAFinishedOneForAWhile()
    {
        var now = DateTimeOffset.Parse("2026-11-11T23:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var agent = Agent("a", AgentKind.Claude, AgentState.Working, 0) with
        {
            Subagents =
            [
                new SubagentInfo("old", "general-purpose", "long done", false, now - AgentSnapshot.DOCKED_SUBAGENT_KEEP - TimeSpan.FromMinutes(1), 1),
                new SubagentInfo("done", "general-purpose", "just done", false, now - TimeSpan.FromMinutes(2), 1),
                new SubagentInfo("early", "Explore", "running since early", true, now - TimeSpan.FromMinutes(5), 1),
                new SubagentInfo("late", "fork", "running, newest", true, now - TimeSpan.FromSeconds(5), 1),
            ],
        };

        Assert.Equal(["late", "early", "done"], agent.DockedSubagents(now).Select(s => s.Id));
    }

    private static AgentSnapshot Agent(string key, AgentKind kind, AgentState state, long tokens, bool isAlive = true)
    {
        return new AgentSnapshot { Key = key, Kind = kind, SessionId = key, Name = key, Surface = "CLI", State = state, IsAlive = isAlive, Tokens = TokenTally.Empty with { Input = tokens }, TranscriptPath = "t", ResumeCommand = "r" };
    }

    private static CanvasState Boxed(params string[] inside)
    {
        var canvas = new CanvasState();
        canvas.Categories.Add(new CanvasCategory { Id = "c", Name = "box", X = 0, Y = 0, Width = 2000, Height = 2000 });
        foreach (var key in inside)
        {
            canvas.Cards[key] = At(100, 100);
        }

        canvas.Cards["outside"] = At(9000, 9000);
        return canvas;
    }

    [Fact]
    public void TheStripCountsTheRunningAgentsInTheBoxOnly()
    {
        var canvas = Boxed("working", "editor", "asked", "input", "finished", "closed");
        var agents = new[]
        {
            Agent("working", AgentKind.Claude, AgentState.Working, 1),
            Agent("editor", AgentKind.Codex, AgentState.UsingEditor, 1),
            Agent("asked", AgentKind.Claude, AgentState.Asked, 1),
            Agent("input", AgentKind.Codex, AgentState.NeedsInput, 1),
            Agent("finished", AgentKind.Claude, AgentState.Finished, 1),
            Agent("closed", AgentKind.Claude, AgentState.Closed, 1, isAlive: false),
            Agent("outside", AgentKind.Codex, AgentState.Working, 1),
        };

        Assert.Equal(new CategoryStats(5, 2, 2, 3, 2), CanvasLayout.StatsOf(canvas.Categories[0], canvas.Cards, agents));
    }

    [Fact]
    public void TheDockGraphsSumTheRunningAgentsInTheBoxByMinute()
    {
        var canvas = Boxed("a", "b", "c", "closed");
        long[] Minutes(long last)
        {
            var spark = new long[SessionTracker.SPARK_MINUTES];
            spark[^1] = last;
            spark[0] = 1;
            return spark;
        }

        var agents = new[]
        {
            Agent("a", AgentKind.Claude, AgentState.Working, 1) with { Spark = Minutes(100), TokenRate = 5 },
            Agent("b", AgentKind.Codex, AgentState.Working, 1) with { Spark = Minutes(50), TokenRate = 2 },
            Agent("c", AgentKind.Claude, AgentState.NeedsInput, 1) with { Spark = [7] },
            Agent("closed", AgentKind.Claude, AgentState.Closed, 1, isAlive: false) with { Spark = Minutes(1000) },
            Agent("outside", AgentKind.Codex, AgentState.Working, 1) with { Spark = Minutes(1000), TokenRate = 99 },
        };

        var graphs = CanvasLayout.GraphsOf(canvas.Categories[0], canvas.Cards, agents);

        Assert.Equal(SessionTracker.SPARK_MINUTES, graphs.TokensPerMinute.Count);
        Assert.Equal(157, graphs.TokensPerMinute[^1]);
        Assert.Equal(2, graphs.TokensPerMinute[0]);
        Assert.Equal(7, graphs.TokenRate);
        Assert.Equal([(AgentState.NeedsInput, 1), (AgentState.Working, 2)], graphs.States);
    }

    [Fact]
    public void ACardDroppedInCountsOnlyWhatItUsesFromThen()
    {
        var canvas = Boxed("a");

        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 1000)]);
        Assert.Equal(0, canvas.Categories[0].Tokens);

        Assert.True(CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 1250)]));
        Assert.Equal(250, canvas.Categories[0].Tokens);
    }

    [Fact]
    public void ACardTakenOutStopsCountingAndStartsFreshIfItComesBack()
    {
        var canvas = Boxed("a");
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 100)]);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 150)]);

        canvas.Cards["a"] = At(9000, 9000);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 900)]);
        canvas.Cards["a"] = At(100, 100);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 1000)]);

        Assert.Equal(50, canvas.Categories[0].Tokens);
    }

    [Fact]
    public void AResetStoresTheStretchAndCardsKeepCounting()
    {
        var canvas = Boxed("a");
        var box = canvas.Categories[0];
        box.TokensSince = NOW.AddHours(-1);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 100)]);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 300)]);

        CanvasLayout.ResetTokens(box, NOW);
        CanvasLayout.AccrueTokens(canvas, [Agent("a", AgentKind.Claude, AgentState.Working, 350)]);

        var stretch = Assert.Single(box.TokenHistory);
        Assert.Equal(200, stretch.Tokens);
        Assert.Equal(NOW.AddHours(-1), stretch.From);
        Assert.Equal(NOW, stretch.To);
        Assert.Equal(NOW, box.TokensSince);
        Assert.Equal(50, box.Tokens);
    }

    [Fact]
    public void CanvasPositionsOfForgottenCardsAreDropped()
    {
        var canvas = new CanvasState();
        canvas.Cards["kept"] = At(1, 1);
        canvas.Cards["forgotten"] = At(2, 2);

        Assert.Equal(1, ManagerStore.PruneCanvas(canvas, key => key == "kept"));

        Assert.Equal(["kept"], canvas.Cards.Keys);
    }
}
