namespace BadPix.Core;

/// <summary>
/// Layer edits as undoable steps. Each one changes the document and returns the step to push; the caller (the canvas
/// controller) pushes it and refreshes the GPU copy. Pure model code: tested without a GPU.
/// </summary>
public static class LayerOps
{
    public static string NextLayerName(Document doc)
    {
        int n = doc.Layers.Count + 1;
        while (doc.Layers.Any(l => l.Name == $"Layer {n}")) n++;
        return $"Layer {n}";
    }

    /// <summary>A new empty layer above the active one, which becomes active.</summary>
    public static HistoryStep Add(Document doc, string? name = null)
    {
        var before = doc.CaptureStack();
        var layer = new Layer(name ?? NextLayerName(doc));
        doc.AddLayerRaw(layer, doc.IndexOf(doc.ActiveLayer) + 1);
        doc.ActiveLayer = layer;
        return new HistoryStep("New layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>A copy of the active layer above it (shares tiles: free until one of them is painted on).</summary>
    public static HistoryStep Duplicate(Document doc)
    {
        var before = doc.CaptureStack();
        var src = doc.ActiveLayer;
        var copy = src.Duplicate(src.Name + " copy");
        doc.AddLayerRaw(copy, doc.IndexOf(src) + 1);
        doc.ActiveLayer = copy;
        return new HistoryStep("Duplicate layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Removes the active layer (not the last one: a document always has a layer).</summary>
    public static HistoryStep? Delete(Document doc)
    {
        if (doc.Layers.Count <= 1) return null;
        var before = doc.CaptureStack();
        int i = doc.IndexOf(doc.ActiveLayer);
        var remaining = before.Layers.Where(s => s.Layer != doc.ActiveLayer).ToList();
        var newActive = remaining[Math.Clamp(i - 1, 0, remaining.Count - 1)].Layer;
        doc.RestoreStack(new LayerStackState(remaining, newActive.Id));
        return new HistoryStep("Delete layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Moves the active layer up (+1) or down (−1) in the stack.</summary>
    public static HistoryStep? Move(Document doc, int delta)
    {
        var before = doc.CaptureStack();
        var list = before.Layers.ToList();
        int i = list.FindIndex(s => s.Layer == doc.ActiveLayer), j = i + delta;
        if (j < 0 || j >= list.Count) return null;
        (list[i], list[j]) = (list[j], list[i]);
        doc.RestoreStack(new LayerStackState(list, before.ActiveId));
        return new HistoryStep(delta > 0 ? "Move layer up" : "Move layer down", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>
    /// Merges the active layer into the one below it. The lower layer keeps its name, opacity and blend mode; the upper
    /// one is composited onto it with its own. Both must be visible (merging something you can't see would surprise).
    /// </summary>
    public static HistoryStep? MergeDown(Document doc)
    {
        var upper = doc.ActiveLayer;
        int i = doc.IndexOf(upper);
        if (i <= 0) return null;
        var lower = doc.Layers[i - 1];
        if (!upper.Visible || !lower.Visible) return null;
        var before = doc.CaptureStack();
        var changes = new List<TileChange>();
        foreach (var (key, tile) in ReferenceCompositor.MergeTiles(lower, upper))
        {
            var old = lower.Tiles.Get(key);
            lower.Tiles.Set(key, tile);
            changes.Add(new TileChange(lower, key, old, lower.Tiles.Get(key)));
        }
        var remaining = before.Layers.Where(s => s.Layer != upper).ToList();
        doc.RestoreStack(new LayerStackState(remaining, lower.Id));
        return new HistoryStep("Merge down", changes, before, doc.CaptureStack());
    }

    /// <summary>
    /// Changes layer properties. Calls with the same <paramref name="mergeKey"/> in quick succession (slider drags) become
    /// one undo step.
    /// </summary>
    public static HistoryStep? SetProperties(Document doc, Layer layer, string label, Action<Layer> change, string? mergeKey = null)
    {
        var before = doc.CaptureStack();
        change(layer);
        var after = doc.CaptureStack();
        if (before.Layers.SequenceEqual(after.Layers)) return null;
        return new HistoryStep(label, stackBefore: before, stackAfter: after) { MergeKey = mergeKey };
    }

    /// <summary>
    /// A new layer from an image's pixels (BGRA8 straight alpha, document size), placed above the active layer.
    /// </summary>
    public static HistoryStep AddFromPixels(Document doc, string name, ReadOnlySpan<byte> bgra)
    {
        var before = doc.CaptureStack();
        var layer = new Layer(name);
        Document.LayerFromBgra(layer.Tiles, doc.Width, doc.Height, bgra);
        doc.AddLayerRaw(layer, doc.IndexOf(doc.ActiveLayer) + 1);
        doc.ActiveLayer = layer;
        return new HistoryStep("Add layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }
}
