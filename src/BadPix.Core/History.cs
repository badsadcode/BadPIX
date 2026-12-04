namespace BadPix.Core;

/// <summary>
/// One undoable step: which tiles changed, what they were before and what they became. Tiles are immutable and shared,
/// so a step costs only the tiles it touched (docs/ARCHITECTURE.md §5.4). Null = transparent (no tile).
/// </summary>
public sealed class HistoryStep(string label, IReadOnlyDictionary<TileKey, TileData?> before, IReadOnlyDictionary<TileKey, TileData?> after)
{
    public string Label { get; } = label;
    public IReadOnlyDictionary<TileKey, TileData?> Before { get; } = before;
    public IReadOnlyDictionary<TileKey, TileData?> After { get; } = after;

    /// <summary>Approximate memory this step keeps alive (tiles may also be shared with the layer or other steps).</summary>
    public long Bytes => (Before.Values.Count(t => t != null) + After.Values.Count(t => t != null)) * (long)Tile.ByteCount;
}

/// <summary>
/// Undo/redo for pixel edits. The budget is in bytes, not steps (a stroke over the whole canvas and a dot cost very
/// different amounts); the oldest steps are dropped first. Applying a step is the caller's job via the callback, so the
/// GPU copy can be updated at the same time as the layer.
/// </summary>
public sealed class History
{
    private readonly LinkedList<HistoryStep> _undo = new();
    private readonly Stack<HistoryStep> _redo = new();

    /// <summary>Default 1 GiB; adjustable in Preferences later.</summary>
    public long BudgetBytes { get; set; } = 1L << 30;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoLabel => _undo.Last?.Value.Label;
    public string? RedoLabel => _redo.TryPeek(out var s) ? s.Label : null;
    public int UndoCount => _undo.Count;
    public long UsedBytes { get; private set; }

    /// <summary>Changes on every edit, undo and redo.</summary>
    public long Revision { get; private set; }

    public event Action? Changed;

    /// <summary>Records a step that has already been applied to the layer.</summary>
    public void Push(HistoryStep step)
    {
        if (step.After.Count == 0) return;
        _undo.AddLast(step);
        UsedBytes += step.Bytes;
        foreach (var s in _redo) UsedBytes -= s.Bytes;
        _redo.Clear();
        while (UsedBytes > BudgetBytes && _undo.Count > 1)
        {
            UsedBytes -= _undo.First!.Value.Bytes;
            _undo.RemoveFirst();
        }
        Revision++;
        Changed?.Invoke();
    }

    /// <summary>Puts the "before" tiles of the last step back through <paramref name="apply"/>. Returns the step, or null.</summary>
    public HistoryStep? Undo(Action<TileKey, TileData?> apply)
    {
        if (_undo.Last is not { } node) return null;
        _undo.RemoveLast();
        var step = node.Value;
        foreach (var (k, t) in step.Before) apply(k, t);
        _redo.Push(step);
        Revision++;
        Changed?.Invoke();
        return step;
    }

    /// <summary>Re-applies the "after" tiles of the last undone step.</summary>
    public HistoryStep? Redo(Action<TileKey, TileData?> apply)
    {
        if (!_redo.TryPop(out var step)) return null;
        foreach (var (k, t) in step.After) apply(k, t);
        _undo.AddLast(step);
        Revision++;
        Changed?.Invoke();
        return step;
    }
}
