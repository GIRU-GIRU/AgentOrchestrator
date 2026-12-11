using AgentManager.Core;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;

namespace AgentManager.Tests;

public sealed class CardSelectionTests
{
    private static AgentSnapshot Agent(string key, int number, bool isMaster = false, bool pinned = false, bool isAlive = true)
    {
        return new AgentSnapshot { Key = key, Kind = AgentKind.Claude, SessionId = key, Name = "agent " + key, Surface = "CLI", State = AgentState.Finished, IsAlive = isAlive, Number = number, IsMasterAgent = isMaster, Pinned = pinned, Tokens = TokenTally.Empty, TranscriptPath = "t", ResumeCommand = "r" };
    }

    [Fact]
    public void ShiftClickAddsAndRemovesOneCard()
    {
        var selection = new CardSelection();
        var a = Agent("a", 1);

        selection.Toggle(a);
        Assert.True(selection.Contains("a"));

        selection.Toggle(a);
        Assert.False(selection.Contains("a"));
    }

    [Fact]
    public void ABoxAddsToWhatIsPickedAndIgnoresCardsNotShown()
    {
        var selection = new CardSelection();
        AgentSnapshot[] shown = [Agent("a", 1), Agent("b", 2), Agent("c", 3)];
        selection.Toggle(shown[0]);

        selection.Add(["b", "gone"], shown);

        Assert.Equal(2, selection.Count);
        Assert.True(selection.Contains("a"));
        Assert.True(selection.Contains("b"));
        Assert.False(selection.Contains("gone"));
    }

    [Fact]
    public void TheDockedMasterAgentCannotBePicked()
    {
        var selection = new CardSelection();
        var docked = Agent("m", 0, isMaster: true, pinned: true);

        selection.Toggle(docked);
        selection.Add(["m"], [docked]);

        Assert.Equal(0, selection.Count);
    }

    [Fact]
    public void ACardThatLeftTheCanvasOrWasDockedLeavesTheSelection()
    {
        var selection = new CardSelection();
        var master = Agent("m", 0, isMaster: true);
        selection.Add(["a", "b", "m"], [Agent("a", 1), Agent("b", 2), master]);

        selection.Keep([Agent("a", 1), master with { Pinned = true }]);

        Assert.Equal(1, selection.Count);
        Assert.True(selection.Contains("a"));
    }

    [Fact]
    public void ClearSaysWhetherAnythingWasPicked()
    {
        var selection = new CardSelection();
        Assert.False(selection.Clear());

        selection.Toggle(Agent("a", 1));

        Assert.True(selection.Clear());
        Assert.Equal(0, selection.Count);
    }

    [Fact]
    public void CloseLeavesOutTheMasterAgentAndCardsAlreadyClosing()
    {
        var selection = new CardSelection();
        AgentSnapshot[] shown = [Agent("c", 3), Agent("a", 1), Agent("m", 0, isMaster: true), Agent("b", 2, isAlive: false), Agent("x", 4)];
        selection.Add(["a", "b", "c", "m", "x"], shown);

        var close = selection.ToClose(shown, agent => agent.Key == "x");

        Assert.Equal(["a", "b", "c"], close.Agents.Select(a => a.Key));
        Assert.True(close.LeavesOutMasterAgent);
        Assert.Equal("agent a, agent b, agent c", close.Names);
    }

    [Fact]
    public void CloseWithoutTheMasterAgentDoesNotMentionHim()
    {
        var selection = new CardSelection();
        AgentSnapshot[] shown = [Agent("a", 1), Agent("m", 0, isMaster: true)];
        selection.Toggle(shown[0]);

        Assert.False(selection.ToClose(shown, _ => false).LeavesOutMasterAgent);
    }
}
