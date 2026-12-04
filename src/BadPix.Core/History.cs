namespace BadPix.Core;

/// <summary>
/// A changed tile of a layer's pixels (or of its mask when <paramref name="Mask"/>): what it was and what it became
/// (null = the default: transparent pixels, white mask).
/// </summary>
public readonly record struct TileChange(Layer Layer, TileKey Key, TileData? Before, TileData? After, bool Mask = false)
{
    /// <summary>The tile set this change applies to, or null when the mask it was made on no longer exists.</summary>
    public TileSet? Target => Mask ? Layer.Mask?.Tiles : Layer.Tiles;
}

/// <summary>
/// One undoable step: changed tiles (any layers) and/or a change to the layer stack (added, removed, reordered layers,
/// changed properties). Tiles are immutable and shared, so a step costs only the tiles it touched (ARCHITECTURE.md §5.4).
/// </summary>
public sealed class HistoryStep
{
    public HistoryStep(string label, IReadOnlyList<TileChange>? tiles = null, LayerStackState? stackBefore = null, LayerStackState? stackAfter = null)
    {
        Label = label;
        Tiles = tiles ?? [];
        StackBefore = stackBefore;
        StackAfter = stackAfter;
    }

    public string Label { get; }
    public IReadOnlyList<TileChange> Tiles { get; private set; }
    public LayerStackState? StackBefore { get; }
    public LayerStackState? StackAfter { get; private set; }
    /// <summary>Steps with the same key pushed in a row (e.g. dragging an opacity slider) merge into one.</summary>
    public string? MergeKey { get; init; }
    internal DateTime PushedUtc { get; set; }
    /// <summary>Identifies the document state right after this step (see <see cref="History.Revision"/>).</summary>
    internal long Id { get; set; }

    public bool IsEmpty => Tiles.Count == 0 && StackAfter == null;

    /// <summary>Approximate memory this step keeps alive (tiles may also be shared with layers or other steps).</summary>
    public long Bytes => Tiles.Sum(t => (t.Before != null ? 1L : 0) + (t.After != null ? 1L : 0)) * Tile.ByteCount;

    internal void Absorb(HistoryStep later)
    {
        StackAfter = later.StackAfter ?? StackAfter;
        if (later.Tiles.Count > 0) Tiles = [.. Tiles, .. later.Tiles];
    }
}

/// <summary>What undo and redo change: the document, plus anything that mirrors it (the GPU copy).</summary>
public interface IHistoryTarget
{
    void SetTile(Layer layer, TileKey key, TileData? tile, bool mask);
    void RestoreStack(LayerStackState state);
}

/// <summary>
/// Undo/redo. The budget is in bytes, not steps (a stroke over the whole canvas and a dot cost very different amounts);
/// the oldest steps are dropped first.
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

    /// <summary>
    /// Identifies the current document state: changes on every edit, and undoing back to an earlier state gives that
    /// state's revision again (so "unsaved changes" is exact after undo/redo).
    /// </summary>
    public long Revision => _undo.Last?.Value.Id ?? 0;
    private long _nextRevision = 1;

    /// <summary>How long consecutive steps with the same <see cref="HistoryStep.MergeKey"/> keep merging.</summary>
    public static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(2);

    public event Action? Changed;

    /// <summary>Records a step that has already been applied to the document.</summary>
    public void Push(HistoryStep step)
    {
        if (step.IsEmpty) return;
        foreach (var s in _redo) UsedBytes -= s.Bytes;
        _redo.Clear();
        var now = DateTime.UtcNow;
        if (step.MergeKey != null && _undo.Last?.Value is { } last && last.MergeKey == step.MergeKey && now - last.PushedUtc < MergeWindow)
        {
            UsedBytes -= last.Bytes;
            last.Absorb(step);
            last.PushedUtc = now;
            last.Id = _nextRevision++;
            UsedBytes += last.Bytes;
        }
        else
        {
            step.PushedUtc = now;
            step.Id = _nextRevision++;
            _undo.AddLast(step);
            UsedBytes += step.Bytes;
        }
        while (UsedBytes > BudgetBytes && _undo.Count > 1)
        {
            UsedBytes -= _undo.First!.Value.Bytes;
            _undo.RemoveFirst();
        }
        Changed?.Invoke();
    }

    public HistoryStep? Undo(IHistoryTarget target)
    {
        if (_undo.Last is not { } node) return null;
        _undo.RemoveLast();
        var step = node.Value;
        if (step.StackBefore != null) target.RestoreStack(step.StackBefore);
        for (int i = step.Tiles.Count - 1; i >= 0; i--) { var t = step.Tiles[i]; target.SetTile(t.Layer, t.Key, t.Before, t.Mask); }
        step.PushedUtc = DateTime.MinValue; // never merge into a step that was undone and redone
        _redo.Push(step);
        Changed?.Invoke();
        return step;
    }

    public HistoryStep? Redo(IHistoryTarget target)
    {
        if (!_redo.TryPop(out var step)) return null;
        if (step.StackAfter != null) target.RestoreStack(step.StackAfter);
        foreach (var t in step.Tiles) target.SetTile(t.Layer, t.Key, t.After, t.Mask);
        _undo.AddLast(step);
        Changed?.Invoke();
        return step;
    }
}

/// <summary>Undo/redo straight onto a document (no GPU): tests, tools.</summary>
public sealed class DocumentHistoryTarget(Document doc) : IHistoryTarget
{
    public void SetTile(Layer layer, TileKey key, TileData? tile, bool mask) => (mask ? layer.Mask?.Tiles : layer.Tiles)?.Set(key, tile);
    public void RestoreStack(LayerStackState state) => doc.RestoreStack(state);
}
