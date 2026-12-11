using AgentManager.Core;
using AgentManager.Core.Model;
using AgentManager.Core.State;

namespace AgentManager.Tests;

public sealed class GridUndoTests
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);

    private static AgentSnapshot Agent(string key, int number = 1, bool pinned = false, AgentKind kind = AgentKind.Claude, bool alive = true, bool isMasterAgent = false)
    {
        return new AgentSnapshot
        {
            Key = key,
            Kind = kind,
            SessionId = key,
            Name = "agent " + key,
            Surface = "CLI",
            IsAlive = alive,
            Number = number,
            Pinned = pinned,
            IsMasterAgent = isMasterAgent,
            TranscriptPath = "a.jsonl",
            ResumeCommand = "claude --resume " + key,
        };
    }

    private static RemovedCard Card(string key, int number = 1, string? previous = null, int index = 0, bool pinned = false, bool isMasterAgent = false)
    {
        return new RemovedCard(key, "agent " + key, number, pinned, previous, index, isMasterAgent);
    }

    [Fact]
    public void EachPressGoesFurtherBackThenThereIsNothingLeft()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a"));
        undo.Remember(Card("b"));
        undo.Remember(Card("c"));

        Assert.Equal("c", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Equal("b", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Equal("a", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Null(undo.TakeLast(_ => true));
    }

    [Fact]
    public void ACardRemovedTwiceIsOneEntryAtItsNewestPlace()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a"));
        undo.Remember(Card("b"));
        undo.Remember(Card("a"));

        Assert.Equal("a", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Equal("b", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Null(undo.TakeLast(_ => true));
    }

    [Fact]
    public void AMasterAgentWhoHasGoneIsPassedOverAndKept()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a"));
        undo.Remember(Card("master", isMasterAgent: true));

        bool MayComeBack(UndoStep step) => step is not RemovedCard { IsMasterAgent: true };

        Assert.Equal("a", (undo.TakeLast(MayComeBack) as RemovedCard)?.Key);
        Assert.Null(undo.TakeLast(MayComeBack));
        Assert.Equal("master", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
    }

    [Fact]
    public void ACardThatCameBackByItselfHasNothingLeftToUndo()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a"));
        undo.Remember(Card("acted"));

        undo.Forget(["acted"]);

        Assert.Equal("a", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
    }

    [Fact]
    public void BringingACardBackClearsWhatHidItAndRestoresItsNumberAndPin()
    {
        var mark = new AgentMark { DismissedAt = NOW, ClosingAt = NOW, Number = 0, Pinned = false, ReadAt = NOW };

        GridUndo.BringBack(Card("a", number: 7, pinned: true), mark, []);

        Assert.Null(mark.DismissedAt);
        Assert.Null(mark.ClosingAt);
        Assert.Equal(7, mark.Number);
        Assert.True(mark.Pinned);
        Assert.Equal(NOW, mark.ReadAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACardBroughtBackShowsAndAClosedAgentReadsAsClosedNotRunning(bool isAlive)
    {
        var mark = new AgentMark { DismissedAt = NOW, Number = 3 };
        Assert.True(AgentHub.IsHidden(mark, isAlive, NOW.AddMinutes(-1)));

        GridUndo.BringBack(Card("a", number: 3), mark, []);

        Assert.False(AgentHub.IsHidden(mark, isAlive, NOW.AddMinutes(-1)));
        var state = StateClassifier.Classify(Agent("a", 3, alive: isAlive), null).State;
        Assert.Equal(isAlive, state != AgentState.Closed);
    }

    [Fact]
    public void AnAgentClosedWithCloseAgentComesBackWithNoCloseStillPending()
    {
        var mark = new AgentMark { ClosingAt = NOW };

        GridUndo.BringBack(Card("a"), mark, []);

        Assert.False(AgentHub.SettleClose(mark, false, NOW.AddMinutes(1)));
        Assert.Null(mark.DismissedAt);
    }

    [Fact]
    public void ItGoesBackRightAfterTheCardBeforeIt()
    {
        var order = new List<string> { "a", "c", "b" };

        GridUndo.BringBack(Card("b", previous: "a", index: 1), new AgentMark(), order);

        Assert.Equal(["a", "b", "c"], order);
    }

    [Fact]
    public void AFirstCardGoesBackToTheFront()
    {
        var order = new List<string> { "b", "c", "a" };

        GridUndo.BringBack(Card("a", previous: null, index: 0), new AgentMark(), order);

        Assert.Equal(["a", "b", "c"], order);
    }

    [Fact]
    public void WithTheCardBeforeItGoneItKeepsItsOldIndex()
    {
        var order = new List<string> { "a", "b", "c" };

        GridUndo.BringBack(Card("x", previous: "gone", index: 1), new AgentMark(), order);

        Assert.Equal(["a", "x", "b", "c"], order);
    }

    [Fact]
    public void AnOldIndexPastTheEndGoesToTheEnd()
    {
        var order = new List<string> { "a" };

        GridUndo.BringBack(Card("x", previous: "gone", index: 9), new AgentMark(), order);

        Assert.Equal(["a", "x"], order);
    }

    [Fact]
    public void ACardsPlaceIsTheCardBeforeItInItsOwnSection()
    {
        var removed = Agent("c");
        var grid = new[] { Agent("pinned", pinned: true), Agent("a"), Agent("codex", kind: AgentKind.Codex), removed, Agent("d") };

        var card = GridUndo.Describe(removed, grid, 3);

        Assert.Equal("a", card.PreviousKey);
        Assert.Equal(3, card.OrderIndex);
    }

    [Fact]
    public void TheFirstCardOfItsSectionHasNoneBeforeIt()
    {
        var removed = Agent("a");
        var grid = new[] { Agent("pinned", pinned: true), removed, Agent("b") };

        Assert.Null(GridUndo.Describe(removed, grid, 1).PreviousKey);
    }

    [Fact]
    public void AnUnsavedPlaceCountsAsTheFront()
    {
        Assert.Equal(0, GridUndo.Describe(Agent("a"), [], -1).OrderIndex);
    }

    [Fact]
    public void ARemovedCardsNumberStaysReservedUntilItIsBack()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a", number: 4));
        undo.Remember(Card("handed-on", number: 0));

        Assert.Equal([4], undo.ReservedNumbers());

        undo.TakeLast(step => step is RemovedCard { Key: "a" });

        Assert.Empty(undo.ReservedNumbers());
    }

    [Fact]
    public void TheMasterAgentIsMarkedAsSuch()
    {
        Assert.True(GridUndo.Describe(Agent("m", isMasterAgent: true), [], 0).IsMasterAgent);
    }
}

public sealed class CardCloseTests
{
    private static AgentSnapshot Agent(AgentState state, bool alive = true, int? pid = 42)
    {
        return new AgentSnapshot
        {
            Key = "claude:a",
            Kind = AgentKind.Claude,
            SessionId = "a",
            Name = "a",
            Surface = "CLI",
            IsAlive = alive,
            Pid = pid,
            State = state,
            TranscriptPath = "a.jsonl",
            ResumeCommand = "claude --resume a",
        };
    }

    [Fact]
    public void OnlyAFinishedCardOffersTheX()
    {
        foreach (var state in Enum.GetValues<AgentState>())
        {
            Assert.Equal(state == AgentState.Finished, CardClose.CanOffer(Agent(state)));
        }
    }

    [Fact]
    public void ACardWithNoKnownWindowCanStillBeTakenOffTheGrid()
    {
        Assert.True(CardClose.CanOffer(Agent(AgentState.Finished, pid: null)));
    }

    [Fact]
    public void AClosedAgentHasNothingToClose()
    {
        Assert.False(CardClose.CanOffer(Agent(AgentState.Finished, alive: false)));
    }
}

/// <summary>A deleted category box comes back with Ctrl+Z, in the same history as the cards.</summary>
public sealed class CategoryUndoTests
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);

    private static RemovedCard Card(string key, int number = 1, bool isMasterAgent = false)
    {
        return new RemovedCard(key, "agent " + key, number, false, null, 0, isMasterAgent);
    }

    private static CanvasCategory Box(string id, string name = "box")
    {
        return new CanvasCategory { Id = id, Name = name, Colour = "#7c6cf0", X = 10, Y = 20, Width = 900, Height = 520, Tokens = 1234 };
    }

    [Fact]
    public void ADeletedCategoryComesBackWholeAtItsPlace()
    {
        var a = Box("a");
        var b = Box("b", "Default");
        var c = Box("c");
        var categories = new List<CanvasCategory> { a, c };

        GridUndo.BringBack(new DeletedCategory(b, 1), categories);

        Assert.Equal(["a", "b", "c"], categories.Select(category => category.Id));
        Assert.Same(b, categories[1]);
        Assert.Equal(1234, categories[1].Tokens);
    }

    [Fact]
    public void ACategoryWhosePlaceIsGoneGoesToTheEndAndIsNeverDoubled()
    {
        var categories = new List<CanvasCategory> { Box("a") };

        GridUndo.BringBack(new DeletedCategory(Box("b"), 5), categories);
        GridUndo.BringBack(new DeletedCategory(Box("b"), 0), categories);

        Assert.Equal(["b", "a"], categories.Select(category => category.Id));
    }

    [Fact]
    public void CardsAndCategoriesComeBackNewestFirst()
    {
        var undo = new GridUndo();
        undo.Remember(Card("a"));
        undo.Remember(new DeletedCategory(Box("box"), 0));
        undo.Remember(Card("b"));

        Assert.Equal("b", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Equal("box", (undo.TakeLast(_ => true) as DeletedCategory)?.Category.Id);
        Assert.Equal("a", (undo.TakeLast(_ => true) as RemovedCard)?.Key);
        Assert.Null(undo.TakeLast(_ => true));
    }

    [Fact]
    public void ACardThatMayNotComeBackDoesNotHideADeletedCategory()
    {
        var undo = new GridUndo();
        undo.Remember(new DeletedCategory(Box("box"), 0));
        undo.Remember(Card("master", isMasterAgent: true));

        Assert.Equal("box", (undo.TakeLast(step => step is not RemovedCard { IsMasterAgent: true }) as DeletedCategory)?.Category.Id);
    }

    [Fact]
    public void ForgettingCardsKeepsADeletedCategoryAndReservesNoNumberForIt()
    {
        var undo = new GridUndo();
        undo.Remember(new DeletedCategory(Box("box"), 0));
        undo.Remember(Card("a", number: 7));

        undo.Forget(["a"]);

        Assert.Empty(undo.ReservedNumbers());
        Assert.IsType<DeletedCategory>(undo.TakeLast(_ => true));
    }

    [Fact]
    public void DeletingACategoryThroughTheHubThenCtrlZPutsItBack()
    {
        var path = Path.Combine(Path.GetTempPath(), "am-undo-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = ManagerStore.Load(path);
            using var hub = new AgentHub(store, path + ".claude", path + ".codex");
            var first = hub.AddCategory(0, 0);
            var second = hub.AddCategory(2000, 0);
            hub.RenameCategory(second.Id, "Default");

            hub.DeleteCategory(second.Id);
            Assert.DoesNotContain(hub.Board().Categories, category => category.Id == second.Id);

            var step = hub.Undo(NOW);

            Assert.Equal(second.Id, (step as DeletedCategory)?.Category.Id);
            Assert.Equal([first.Id, second.Id], hub.Board().Categories.Select(category => category.Id));
            Assert.Equal("Default", hub.Board().Categories[1].Name);

            Assert.Equal(second.Id, (hub.Undo(NOW) as CreatedCategory)?.Id);
            Assert.Equal(first.Id, (hub.Undo(NOW) as CreatedCategory)?.Id);
            Assert.Empty(hub.Board().Categories);
            Assert.Null(hub.Undo(NOW));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>Every hand edit of the layout is one Ctrl+Z step, in the same newest-first history as the closes and deleted boxes.</summary>
public sealed class CanvasEditUndoTests : IDisposable
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 25, 15, 0, 0, TimeSpan.Zero);

    private readonly string path = Path.Combine(Path.GetTempPath(), "am-undo-" + Guid.NewGuid().ToString("N") + ".json");

    private readonly ManagerStore store;

    private readonly AgentHub hub;

    public CanvasEditUndoTests()
    {
        store = ManagerStore.Load(path);
        hub = new AgentHub(store, path + ".claude", path + ".codex");
    }

    public void Dispose()
    {
        hub.Dispose();
        File.Delete(path);
    }

    /// <summary>Cards placed the way a spawn places them: straight into the store, which is never an undo step.</summary>
    private void Place(params (string Key, double X, double Y)[] cards)
    {
        store.Change(data =>
        {
            var z = 0;
            foreach (var (key, x, y) in cards)
            {
                data.Marks[key] = new AgentMark { FirstSeen = NOW, LastSeen = NOW };
                data.Canvas.Cards[key] = new CanvasPoint { X = x, Y = y, Z = ++z };
            }
        });
    }

    private CanvasPoint At(string key) => hub.Board().Cards[key];

    private CanvasCategory Box(string id) => hub.Board().Categories.Single(category => category.Id == id);

    [Fact]
    public void APlacedCardIsNoStepAndADragIs()
    {
        Place(("a", 10, 20));
        Assert.Null(hub.Undo(NOW));

        hub.MoveCards([new CanvasCardMove("a", 500, 600)]);
        var step = hub.Undo(NOW);

        Assert.IsType<CanvasEdit>(step);
        Assert.Equal((10, 20, 1), (At("a").X, At("a").Y, At("a").Z));
        Assert.Null(hub.Undo(NOW));
    }

    [Fact]
    public void AGroupDragIsOneStep()
    {
        Place(("a", 0, 0), ("b", 300, 0), ("c", 600, 0));
        hub.MoveCards([new CanvasCardMove("a", 0, 400), new CanvasCardMove("b", 300, 400), new CanvasCardMove("c", 600, 400)]);

        hub.Undo(NOW);

        Assert.Equal([0d, 0d, 0d], new[] { "a", "b", "c" }.Select(key => At(key).Y));
        Assert.Null(hub.Undo(NOW));
    }

    [Fact]
    public void ADropWhereTheDragStartedIsNoStep()
    {
        Place(("a", 10, 20));

        hub.MoveCards([new CanvasCardMove("a", 10, 20)]);

        Assert.Null(hub.Undo(NOW));
    }

    [Fact]
    public void EachDragUndoesNewestFirst()
    {
        Place(("a", 0, 0));
        hub.MoveCards([new CanvasCardMove("a", 100, 0)]);
        hub.MoveCards([new CanvasCardMove("a", 200, 0)]);

        hub.Undo(NOW);
        Assert.Equal(100, At("a").X);
        hub.Undo(NOW);
        Assert.Equal(0, At("a").X);
    }

    [Fact]
    public void RedoDoesTheDragAgainUntilSomethingNewIsDone()
    {
        Place(("a", 0, 0), ("b", 0, 0));
        hub.MoveCards([new CanvasCardMove("a", 100, 0)]);
        hub.Undo(NOW);

        Assert.IsType<CanvasEdit>(hub.Redo(NOW));
        Assert.Equal(100, At("a").X);
        Assert.Null(hub.Redo(NOW));

        hub.Undo(NOW);
        hub.MoveCards([new CanvasCardMove("b", 50, 0)]);
        Assert.Null(hub.Redo(NOW));
        Assert.Equal(0, At("a").X);
    }

    [Fact]
    public void ABoxMovedWithTheCardsOnItIsOneStep()
    {
        Place(("in", 120, 120), ("out", 3000, 0));
        var box = hub.AddCategory(100, 100);
        hub.MoveCategory(box.Id, 700, 100, [new CanvasCardMove("in", 720, 120)]);

        hub.Undo(NOW);

        Assert.Equal((100, 100), (Box(box.Id).X, Box(box.Id).Y));
        Assert.Equal((120, 120), (At("in").X, At("in").Y));
        Assert.Equal(3000, At("out").X);
        Assert.IsType<CreatedCategory>(hub.Undo(NOW));
    }

    [Fact]
    public void ResizeRenameAndRecolourEachUndoAndKeepTheTokensCountedSince()
    {
        var box = hub.AddCategory(0, 0);
        hub.RenameCategory(box.Id, "Frontend");
        var made = Box(box.Id);

        hub.ResizeCategory(box.Id, made.Width + 400, made.Height + 200);
        hub.RenameCategory(box.Id, "Backend");
        hub.RecolourCategory(box.Id, "#2fa8a0");
        store.Change(data => data.Canvas.Categories[0].Tokens = 5000);

        hub.Undo(NOW);
        Assert.Equal(made.Colour, Box(box.Id).Colour);
        hub.Undo(NOW);
        Assert.Equal("Frontend", Box(box.Id).Name);
        hub.Undo(NOW);
        Assert.Equal((made.Width, made.Height), (Box(box.Id).Width, Box(box.Id).Height));
        Assert.Equal(5000, Box(box.Id).Tokens);
    }

    [Fact]
    public void AnEditThatChangesNothingIsNoStep()
    {
        var box = hub.AddCategory(0, 0);
        var made = Box(box.Id);
        hub.MoveCards([]);
        hub.ResizeCategory(box.Id, made.Width, made.Height);
        hub.RecolourCategory(box.Id, made.Colour);

        Assert.IsType<CreatedCategory>(hub.Undo(NOW));
    }

    [Fact]
    public void NamingABoxJustMadeIsPartOfMakingItAndRedoBringsItBackNamed()
    {
        var box = hub.AddCategory(0, 0);
        hub.RenameCategory(box.Id, "Frontend");

        Assert.Equal(box.Id, (hub.Undo(NOW) as CreatedCategory)?.Id);
        Assert.Empty(hub.Board().Categories);
        Assert.Null(hub.Undo(NOW));

        Assert.IsType<DeletedCategory>(hub.Redo(NOW));
        Assert.Equal("Frontend", Box(box.Id).Name);
    }

    [Fact]
    public void AnUndoPutsBackOnlyWhatTheEditChanged()
    {
        var box = hub.AddCategory(0, 0);
        hub.RenameCategory(box.Id, "Frontend");
        hub.MoveCategory(box.Id, 300, 0, []);
        hub.RenameCategory(box.Id, "Backend");
        var grown = Box(box.Id).Height + 220;
        store.Change(data => data.Canvas.Categories[0].Height = grown);

        hub.Undo(NOW);
        Assert.Equal(("Frontend", grown), (Box(box.Id).Name, Box(box.Id).Height));
        hub.Undo(NOW);
        Assert.Equal((0, grown), (Box(box.Id).X, Box(box.Id).Height));
    }

    [Fact]
    public void OnlyTheFirstNamingOfANewBoxIsPartOfMakingIt()
    {
        var box = hub.AddCategory(0, 0);
        hub.RenameCategory(box.Id, "First");
        hub.RenameCategory(box.Id, "Second");

        hub.Undo(NOW);
        Assert.Equal("First", Box(box.Id).Name);
        Assert.Equal("First", (hub.Undo(NOW) as CreatedCategory)?.Name);
        Assert.Empty(hub.Board().Categories);
    }

    [Fact]
    public void APinUndoes()
    {
        Place(("a", 0, 0));
        hub.TogglePin("a");
        Assert.True(store.Read(data => data.Marks["a"].Pinned));

        hub.Undo(NOW);

        Assert.False(store.Read(data => data.Marks["a"].Pinned));
    }

    [Fact]
    public void AStepWhoseCardHasGoneDoesNotSpendAPress()
    {
        Place(("a", 0, 0), ("b", 0, 0));
        hub.MoveCards([new CanvasCardMove("a", 100, 0)]);
        hub.MoveCards([new CanvasCardMove("b", 100, 0)]);
        store.Change(data => data.Canvas.Cards.Remove("b"));

        hub.Undo(NOW);

        Assert.Equal(0, At("a").X);
    }

    [Fact]
    public void AGroupWithOneCardGoneStillPutsTheOthersBack()
    {
        Place(("a", 0, 0), ("b", 0, 0));
        hub.MoveCards([new CanvasCardMove("a", 100, 0), new CanvasCardMove("b", 100, 0)]);
        store.Change(data => data.Canvas.Cards.Remove("b"));

        hub.Undo(NOW);

        Assert.Equal(0, At("a").X);
        Assert.False(hub.Board().Cards.ContainsKey("b"));
    }

    [Fact]
    public void ADockedCardsSpotIsTheOneKeptForWhenHeIsUndocked()
    {
        var data = new StoreData();
        data.Canvas.Parked["master"] = new CanvasPoint { X = 900, Y = 900 };

        GridUndo.Apply(CanvasEdit.Of("moved back", cards: [new CardSpot("master", 10, 20, 1)]), data);

        Assert.False(data.Canvas.Cards.ContainsKey("master"));
        Assert.Equal(10, data.Canvas.Parked["master"].X);
    }

    [Fact]
    public void AMoveGoesOnWithTheCardWhenItsWindowStartsAnotherSession()
    {
        var undo = new GridUndo();
        undo.Remember(CanvasEdit.Of("moved back", cards: [new CardSpot("old", 10, 20, 1)], pins: [new CardPin("old", true)]));
        undo.Rekey("old", "new");
        var data = new StoreData();
        data.Canvas.Cards["new"] = new CanvasPoint { X = 500, Y = 500 };
        data.Marks["new"] = new AgentMark();

        GridUndo.Apply((CanvasEdit)undo.TakeLast(_ => true)!, data);

        Assert.Equal(10, data.Canvas.Cards["new"].X);
        Assert.True(data.Marks["new"].Pinned);
    }

    [Fact]
    public void ClosesAndLayoutEditsShareOneHistory()
    {
        var undo = new GridUndo();
        undo.Remember(new RemovedCard("a", "agent a", 1, false, null, 0, false));
        undo.Remember(CanvasEdit.Of("moved back", cards: [new CardSpot("b", 0, 0, 1)]));
        undo.Remember(new DeletedCategory(new CanvasCategory { Id = "box" }, 0));

        Assert.IsType<DeletedCategory>(undo.TakeLast(_ => true));
        Assert.IsType<CanvasEdit>(undo.TakeLast(_ => true));
        Assert.IsType<RemovedCard>(undo.TakeLast(_ => true));
    }

    [Fact]
    public void ACardCtrlZBroughtBackStaysRedoableWhileItIsOnTheCanvas()
    {
        var undo = new GridUndo();
        undo.Undone(new ShownCard("a", "agent a"));

        undo.Forget(["a"]);

        Assert.IsType<ShownCard>(undo.TakeLastRedo(_ => true));
    }
}
