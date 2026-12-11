namespace AgentManager.Core.Sfx;

/// <summary>
/// Undo and redo for the recorder's edits (clips and knobs). <see cref="Record"/> takes the state as it was before a
/// change; a new change after an undo drops what could have been redone, as every editor does.
/// </summary>
public sealed class EditHistory<T>
{
    private readonly List<T> undo = [];

    private readonly List<T> redo = [];

    public EditHistory(int limit = 100)
    {
        Limit = limit;
    }

    public int Limit { get; }

    public bool CanUndo => undo.Count > 0;

    public bool CanRedo => redo.Count > 0;

    public void Record(T before)
    {
        undo.Add(before);
        if (undo.Count > Limit)
        {
            undo.RemoveAt(0);
        }

        redo.Clear();
    }

    /// <summary>The state to go back to, given the one now showing (kept for redo); none when there is nothing to undo.</summary>
    public bool TryUndo(T current, out T previous)
    {
        return Step(undo, redo, current, out previous);
    }

    public bool TryRedo(T current, out T next)
    {
        return Step(redo, undo, current, out next);
    }

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
    }

    private static bool Step(List<T> from, List<T> to, T current, out T state)
    {
        if (from.Count == 0)
        {
            state = current;
            return false;
        }

        state = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(current);
        return true;
    }
}
