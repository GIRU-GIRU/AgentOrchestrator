using AgentManager.Core.Model;

namespace AgentManager.Core;

/// <summary>Who a <c>Close N windows</c> would close, in card order, and whether the Master Agent was in the selection and left out.</summary>
public sealed record SelectionClose(IReadOnlyList<AgentSnapshot> Agents, bool LeavesOutMasterAgent)
{
    public string Names => string.Join(", ", Agents.Select(a => a.Name));
}

/// <summary>
/// The cards picked together:
/// Shift+drag on empty canvas adds the cards whose centres it covers, Shift+click adds or removes one, a plain click on empty canvas or
/// Esc clears it. Apart from the keyboard's one selected card, which arrows, Enter and F2 act on.
/// </summary>
public sealed class CardSelection
{
    private readonly HashSet<string> keys = [];

    public int Count => keys.Count;

    public bool Contains(string key) => keys.Contains(key);

    /// <summary>The docked Master Agent is not on the canvas, so neither a box nor a group drag can take him along.</summary>
    public static bool MayPick(AgentSnapshot agent)
    {
        return !CanvasLayout.IsDocked(agent);
    }

    public void Toggle(AgentSnapshot agent)
    {
        if (!keys.Remove(agent.Key) && MayPick(agent))
        {
            keys.Add(agent.Key);
        }
    }

    /// <summary>A box adds to what is picked, as Shift does everywhere else; keys the canvas does not show are ignored.</summary>
    public void Add(IEnumerable<string> picked, IEnumerable<AgentSnapshot> shown)
    {
        var mayPick = shown.Where(MayPick).Select(a => a.Key).ToHashSet();
        keys.UnionWith(picked.Where(mayPick.Contains));
    }

    /// <summary>Returns whether anything was picked, so Esc can fall through to what it did before when nothing was.</summary>
    public bool Clear()
    {
        var had = keys.Count > 0;
        keys.Clear();
        return had;
    }

    /// <summary>A card that left the canvas, or was docked, leaves the selection, so it is never closed or moved unseen.</summary>
    public void Keep(IEnumerable<AgentSnapshot> shown)
    {
        var stay = shown.Where(MayPick).Select(a => a.Key).ToHashSet();
        keys.IntersectWith(stay);
    }

    /// <summary>The Master Agent is never closed this way (closed means gone until New MASTER AGENT), and a card already closing is not asked twice.</summary>
    public SelectionClose ToClose(IEnumerable<AgentSnapshot> shown, Func<AgentSnapshot, bool> isClosing)
    {
        var picked = shown.Where(a => keys.Contains(a.Key)).OrderBy(a => a.Number).ThenBy(a => a.Key).ToList();
        return new SelectionClose(picked.Where(a => !a.IsMasterAgent && !isClosing(a)).ToList(), picked.Any(a => a.IsMasterAgent));
    }
}
