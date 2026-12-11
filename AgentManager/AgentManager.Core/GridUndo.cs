using AgentManager.Core.Model;
using AgentManager.Core.State;

namespace AgentManager.Core;

/// <summary>One thing the user did to the grid by hand, which Ctrl+Z takes back and Ctrl+Shift+Z or Ctrl+Y does again.</summary>
public abstract record UndoStep;

public sealed record RemovedCard(string Key, string Name, int Number, bool Pinned, string? PreviousKey, int OrderIndex, bool IsMasterAgent) : UndoStep;

/// <summary>A card Ctrl+Z brought back, which redo takes off the canvas again. Only its mark changes: redo never closes a window.</summary>
public sealed record ShownCard(string Key, string Name) : UndoStep;

/// <summary>A category box as it was when deleted, and where it stood in the list, so it comes back with its name, colour, size and token stretches.</summary>
public sealed record DeletedCategory(CanvasCategory Category, int Index) : UndoStep;

/// <summary>A box the user made; undoing it takes it away whole, so a redo brings it back as it was. Its first naming is part of making it.</summary>
public sealed record CreatedCategory(string Id, string Name, bool IsNamed = false) : UndoStep;

/// <summary>A card's spot before an edit. Its z comes back too, so a card under another before a drag is under it again.</summary>
public sealed record CardSpot(string Key, double X, double Y, int Z);

/// <summary>
/// The parts of a box an edit changed, each null when it did not: a rename never puts back a height a dispatch has grown since. Never its
/// token counts: those went on counting, and the user did not change them.
/// </summary>
public sealed record BoxShape(string Id, string? Name = null, string? Colour = null, double? X = null, double? Y = null, double? Width = null, double? Height = null)
{
    public static BoxShape Of(CanvasCategory category) => new(category.Id, category.Name, category.Colour, category.X, category.Y, category.Width, category.Height);

    /// <summary>Only what differs between this and the box now; null when nothing does.</summary>
    public BoxShape? ChangedIn(CanvasCategory now)
    {
        var shape = new BoxShape(Id,
            Name is not null && Name != now.Name ? Name : null,
            Colour is not null && Colour != now.Colour ? Colour : null,
            X is { } x && x != now.X ? x : null,
            Y is { } y && y != now.Y ? y : null,
            Width is { } w && w != now.Width ? w : null,
            Height is { } h && h != now.Height ? h : null);
        return shape == new BoxShape(Id) ? null : shape;
    }

    /// <summary>Writes the fields this holds and returns the same fields as the box had them.</summary>
    public BoxShape PutBack(CanvasCategory box)
    {
        var was = new BoxShape(Id, Name is null ? null : box.Name, Colour is null ? null : box.Colour, X is null ? null : box.X, Y is null ? null : box.Y,
            Width is null ? null : box.Width, Height is null ? null : box.Height);
        box.Name = Name ?? box.Name;
        box.Colour = Colour ?? box.Colour;
        box.X = X ?? box.X;
        box.Y = Y ?? box.Y;
        box.Width = Width ?? box.Width;
        box.Height = Height ?? box.Height;
        return was;
    }
}

public sealed record CardPin(string Key, bool Pinned);

/// <summary>
/// One hand edit of the layout, held as what it changed from: a card or a picked group dragged, a box moved with the cards it carried,
/// resized, renamed or recoloured, a pin toggled. Applying it puts those values back and gives the edit that undoes that.
/// </summary>
public sealed record CanvasEdit(string What, IReadOnlyList<CardSpot> Cards, IReadOnlyList<BoxShape> Boxes, IReadOnlyList<CardPin> Pins) : UndoStep
{
    public static CanvasEdit Of(string what, IEnumerable<CardSpot>? cards = null, IEnumerable<BoxShape>? boxes = null, IEnumerable<CardPin>? pins = null)
    {
        return new CanvasEdit(what, cards?.ToList() ?? [], boxes?.ToList() ?? [], pins?.ToList() ?? []);
    }
}

/// <summary>
/// What Ctrl+Z takes back, newest first, in this run of the manager: the cards taken off the canvas, the boxes deleted or made, and every
/// hand edit of the layout. It only changes marks and the layout: it never starts, resumes or closes anything, so an agent whose process
/// has gone comes back as a closed card for the user to resume. What undo takes back goes on the redo list until the user does something new.
/// </summary>
public sealed class GridUndo
{
    private readonly Lock gate = new();

    private readonly List<UndoStep> steps = [];

    private readonly List<UndoStep> redos = [];

    /// <summary>The previous card in its own section is what keeps its place: a drag moves every hidden card to the end of the saved order, so an index alone would not.</summary>
    public static RemovedCard Describe(AgentSnapshot agent, IEnumerable<AgentSnapshot> grid, int orderIndex)
    {
        var previous = grid.TakeWhile(a => a.Key != agent.Key).LastOrDefault(a => a.Kind == agent.Kind && a.Pinned == agent.Pinned);
        return new RemovedCard(agent.Key, agent.Name, agent.Number, agent.Pinned, previous?.Key, Math.Max(0, orderIndex), agent.IsMasterAgent);
    }

    /// <summary>Something new the user did: it goes on top, and what was undone before it can no longer be done again.</summary>
    public void Remember(UndoStep step)
    {
        lock (gate)
        {
            if (step is RemovedCard card)
            {
                steps.RemoveAll(old => old is RemovedCard removed && removed.Key == card.Key);
            }

            steps.Add(step);
            redos.Clear();
        }
    }

    /// <summary>The step a redo did, back on the undo list, without clearing what is still left to redo.</summary>
    public void Redone(UndoStep step)
    {
        lock (gate)
        {
            steps.Add(step);
        }
    }

    /// <summary>The step that undoes the one just undone.</summary>
    public void Undone(UndoStep inverse)
    {
        lock (gate)
        {
            redos.Add(inverse);
        }
    }

    /// <summary>Swaps the newest step for another when it matches, at once, so nothing can come between the look and the swap.</summary>
    public bool ReplaceNewest(Func<UndoStep, UndoStep?> replace)
    {
        lock (gate)
        {
            if (steps.Count == 0 || replace(steps[^1]) is not { } replacement)
            {
                return false;
            }

            steps[^1] = replacement;
            return true;
        }
    }

    /// <summary>The newest step that may be undone; one that may not yet (a Master Agent who has gone) is passed over and kept.</summary>
    public UndoStep? TakeLast(Func<UndoStep, bool> mayApply)
    {
        lock (gate)
        {
            return Take(steps, mayApply);
        }
    }

    public UndoStep? TakeLastRedo(Func<UndoStep, bool> mayApply)
    {
        lock (gate)
        {
            return Take(redos, mayApply);
        }
    }

    private static UndoStep? Take(List<UndoStep> list, Func<UndoStep, bool> mayApply)
    {
        var index = list.FindLastIndex(step => mayApply(step));
        if (index < 0)
        {
            return null;
        }

        var taken = list[index];
        list.RemoveAt(index);
        return taken;
    }

    /// <summary>Steps with nothing left to act on (every card and box they name has gone) would spend a press doing nothing.</summary>
    public void Drop(Func<UndoStep, bool> isDead)
    {
        lock (gate)
        {
            steps.RemoveAll(step => isDead(step));
            redos.RemoveAll(step => isDead(step));
        }
    }

    /// <summary>A card that came back by itself (it acted, or its window refused to close) has nothing left to undo. A card Ctrl+Z showed stays redoable: it is on the canvas because of the undo.</summary>
    public void Forget(IEnumerable<string> keys)
    {
        var gone = keys.ToHashSet();
        lock (gate)
        {
            steps.RemoveAll(step => step is RemovedCard card && gone.Contains(card.Key));
        }
    }

    /// <summary>The same window moved on to another session (/clear): its moves and pins go on with the card.</summary>
    public void Rekey(string oldKey, string newKey)
    {
        lock (gate)
        {
            Rekey(steps, oldKey, newKey);
            Rekey(redos, oldKey, newKey);
        }
    }

    private static void Rekey(List<UndoStep> list, string oldKey, string newKey)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is CanvasEdit edit && (edit.Cards.Any(c => c.Key == oldKey) || edit.Pins.Any(p => p.Key == oldKey)))
            {
                list[i] = edit with
                {
                    Cards = edit.Cards.Select(c => c.Key == oldKey ? c with { Key = newKey } : c).ToList(),
                    Pins = edit.Pins.Select(p => p.Key == oldKey ? p with { Key = newKey } : p).ToList(),
                };
            }
        }
    }

    /// <summary>A new agent takes the lowest free number, so a removed card's would be gone by the time it comes back.</summary>
    public IReadOnlyList<int> ReservedNumbers()
    {
        lock (gate)
        {
            return steps.OfType<RemovedCard>().Select(card => card.Number).Where(n => n > 0).ToList();
        }
    }

    public static void BringBack(RemovedCard card, AgentMark mark, List<string> order)
    {
        mark.DismissedAt = null;
        mark.ClosingAt = null;
        mark.Number = card.Number;
        mark.Pinned = card.Pinned;
        order.Remove(card.Key);
        var previous = card.PreviousKey is null ? -1 : order.IndexOf(card.PreviousKey);
        var isAnchorGone = card.PreviousKey is not null && previous < 0;
        order.Insert(isAnchorGone ? Math.Min(card.OrderIndex, order.Count) : previous + 1, card.Key);
    }

    /// <summary>Back at its old place in the list, so it draws behind the same boxes as before.</summary>
    public static CreatedCategory BringBack(DeletedCategory deleted, List<CanvasCategory> categories)
    {
        categories.RemoveAll(category => category.Id == deleted.Category.Id);
        categories.Insert(Math.Clamp(deleted.Index, 0, categories.Count), deleted.Category);
        return new CreatedCategory(deleted.Category.Id, deleted.Category.Name);
    }

    /// <summary>The box goes whole; null when it has gone already.</summary>
    public static DeletedCategory? TakeAway(CreatedCategory created, List<CanvasCategory> categories)
    {
        var index = categories.FindIndex(category => category.Id == created.Id);
        if (index < 0)
        {
            return null;
        }

        var deleted = new DeletedCategory(categories[index], index);
        categories.RemoveAt(index);
        return deleted;
    }

    /// <summary>
    /// The edit's values back in place, and the edit that puts back what they replaced. A card or box that has gone is skipped; a docked
    /// card's spot is the one kept for when he is undocked, since a docked card is not on the canvas.
    /// </summary>
    public static CanvasEdit Apply(CanvasEdit edit, StoreData data)
    {
        var canvas = data.Canvas;
        var cards = new List<CardSpot>();
        foreach (var spot in edit.Cards)
        {
            var place = canvas.Cards.ContainsKey(spot.Key) ? canvas.Cards : canvas.Parked.ContainsKey(spot.Key) ? canvas.Parked : null;
            if (place is null)
            {
                continue;
            }

            var now = place[spot.Key];
            cards.Add(new CardSpot(spot.Key, now.X, now.Y, now.Z));
            place[spot.Key] = new CanvasPoint { X = spot.X, Y = spot.Y, Z = spot.Z };
        }

        var boxes = new List<BoxShape>();
        foreach (var shape in edit.Boxes)
        {
            if (canvas.Categories.FirstOrDefault(category => category.Id == shape.Id) is not { } box)
            {
                continue;
            }

            boxes.Add(shape.PutBack(box));
        }

        var pins = new List<CardPin>();
        foreach (var pin in edit.Pins)
        {
            if (data.Marks.TryGetValue(pin.Key, out var mark))
            {
                pins.Add(new CardPin(pin.Key, mark.Pinned));
                mark.Pinned = pin.Pinned;
            }
        }

        return new CanvasEdit(edit.What, cards, boxes, pins);
    }

    /// <summary>The keys and ids still on the canvas, read in one go so a step can be judged without holding the store.</summary>
    public sealed record Targets(IReadOnlySet<string> Cards, IReadOnlySet<string> Boxes, IReadOnlySet<string> Marks)
    {
        public static Targets Of(StoreData data) => new(data.Canvas.Cards.Keys.Concat(data.Canvas.Parked.Keys).ToHashSet(),
            data.Canvas.Categories.Select(category => category.Id).ToHashSet(), data.Marks.Keys.ToHashSet());
    }

    /// <summary>Whether anything the edit names is still there to put back.</summary>
    public static bool HasTarget(CanvasEdit edit, Targets targets)
    {
        return edit.Cards.Any(spot => targets.Cards.Contains(spot.Key)) || edit.Boxes.Any(shape => targets.Boxes.Contains(shape.Id)) || edit.Pins.Any(pin => targets.Marks.Contains(pin.Key));
    }

    /// <summary>
    /// The edit cut down to what the layout now differs in: a card dropped where it started, a box field left as it was. Null when nothing
    /// changed (a drop where the drag started, the same colour, a cleaned name equal to the old one), which is no step.
    /// </summary>
    public static CanvasEdit? Trim(CanvasEdit before, StoreData data)
    {
        var canvas = data.Canvas;
        var cards = before.Cards.Where(spot => canvas.Cards.TryGetValue(spot.Key, out var now) && (now.X != spot.X || now.Y != spot.Y)).ToList();
        var boxes = before.Boxes.Select(shape => canvas.Categories.FirstOrDefault(category => category.Id == shape.Id) is { } box ? shape.ChangedIn(box) : null).OfType<BoxShape>().ToList();
        var pins = before.Pins.Where(pin => data.Marks.TryGetValue(pin.Key, out var mark) && mark.Pinned != pin.Pinned).ToList();
        return cards.Count + boxes.Count + pins.Count == 0 ? null : new CanvasEdit(before.What, cards, boxes, pins);
    }
}
