namespace BadPix.Core;

/// <summary>
/// Layer edits as undoable steps. Each one changes the document and returns the step to push (null = not possible
/// here); the caller (the canvas controller) pushes it and refreshes the GPU copy. Pure model code: tested without a GPU.
/// </summary>
public static class LayerOps
{
    public static string NextName(Document doc, string prefix)
    {
        var names = doc.AllLayers().Select(l => l.Name).ToHashSet();
        int n = 1;
        while (names.Contains($"{prefix} {n}")) n++;
        return $"{prefix} {n}";
    }

    public static string NextLayerName(Document doc) => NextName(doc, "Layer");

    /// <summary>Where a new layer goes: inside the active group (on top), or just above the active layer.</summary>
    private static (List<Layer> List, int Index) InsertionPoint(Document doc)
    {
        var a = doc.ActiveLayer;
        if (a.IsGroup && !a.Collapsed && doc.DepthOf(a) + 1 < Document.MaxDepth) return (a.ChildList, a.ChildList.Count);
        var list = doc.SiblingsOf(a);
        return (list, list.IndexOf(a) + 1);
    }

    internal static HistoryStep Insert(Document doc, Layer layer, string label)
    {
        var before = doc.CaptureStack();
        var (list, index) = InsertionPoint(doc);
        list.Insert(index, layer);
        doc.ActiveLayer = layer;
        return new HistoryStep(label, stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>A new empty layer above the active one (or on top inside the active group); it becomes active.</summary>
    public static HistoryStep Add(Document doc, string? name = null) => Insert(doc, new Layer(name ?? NextLayerName(doc)), "New layer");

    /// <summary>
    /// A new adjustment layer above the active one (named after the adjustment), with an all-white mask ready to paint
    /// on, so the brush immediately decides where it applies.
    /// </summary>
    public static HistoryStep AddAdjustment(Document doc, Adjustment adjustment)
    {
        var layer = new Layer(NextName(doc, adjustment.Title)) { Adjustment = adjustment, Mask = new LayerMask() };
        var step = Insert(doc, layer, "New " + adjustment.Title.ToLowerInvariant() + " layer");
        doc.EditMask = true;
        return new HistoryStep(step.Label, stackBefore: step.StackBefore, stackAfter: doc.CaptureStack());
    }

    /// <summary>Changes an adjustment layer's settings; quick successive edits (slider drags) become one undo step.</summary>
    public static HistoryStep? SetAdjustment(Document doc, Layer layer, Adjustment adjustment) =>
        layer.IsAdjustment
            ? SetProperties(doc, layer, "Change " + adjustment.Title.ToLowerInvariant(), l => l.Adjustment = adjustment, "adjust:" + layer.Id)
            : null;

    /// <summary>A new empty group, like <see cref="Add"/>.</summary>
    public static HistoryStep AddGroup(Document doc) => Insert(doc, new Layer(NextName(doc, "Group"), isGroup: true), "New group");

    /// <summary>A new layer from an image's pixels (BGRA8 straight alpha, document size).</summary>
    public static HistoryStep AddFromPixels(Document doc, string name, ReadOnlySpan<byte> bgra)
    {
        var layer = new Layer(name);
        Document.LayerFromBgra(layer.Tiles, doc.Width, doc.Height, bgra);
        return Insert(doc, layer, "Add layer");
    }

    /// <summary>A copy of the active layer or group above it (shares tiles: free until one of them is painted on).</summary>
    public static HistoryStep Duplicate(Document doc)
    {
        var before = doc.CaptureStack();
        var src = doc.ActiveLayer;
        var copy = src.Duplicate(src.Name + " copy");
        var list = doc.SiblingsOf(src);
        list.Insert(list.IndexOf(src) + 1, copy);
        doc.ActiveLayer = copy;
        return new HistoryStep(src.IsGroup ? "Duplicate group" : "Duplicate layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Removes the active layer or group (with its contents). A document always keeps at least one layer.</summary>
    public static HistoryStep? Delete(Document doc)
    {
        var a = doc.ActiveLayer;
        if (doc.RasterLayers().All(l => a.SelfAndDescendants().Contains(l))) return null; // would leave no layer with pixels
        var before = doc.CaptureStack();
        var list = doc.SiblingsOf(a);
        int i = list.IndexOf(a);
        var parent = doc.ParentOf(a);
        list.RemoveAt(i);
        doc.ActiveLayer = list.Count > 0 ? list[Math.Clamp(i - 1, 0, list.Count - 1)] : parent ?? doc.Layers[^1];
        return new HistoryStep(a.IsGroup ? "Delete group" : "Delete layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>
    /// Moves the active layer up (+1) or down (−1). Past the edge of its group it steps out of the group; onto an
    /// expanded group it steps into it (at the near end), so any position can be reached with the two keys.
    /// </summary>
    public static HistoryStep? Move(Document doc, int delta)
    {
        var a = doc.ActiveLayer;
        var before = doc.CaptureStack();
        var list = doc.SiblingsOf(a);
        int i = list.IndexOf(a), j = i + delta;
        if (j < 0 || j >= list.Count)
        {
            var parent = doc.ParentOf(a);
            if (parent == null) return null;
            var outer = doc.SiblingsOf(parent);
            list.RemoveAt(i);
            outer.Insert(outer.IndexOf(parent) + (delta > 0 ? 1 : 0), a);
        }
        else if (list[j] is { IsGroup: true, Collapsed: false } g && doc.DepthOf(g) + 1 + Height(a) <= Document.MaxDepth)
        {
            list.RemoveAt(i);
            g.ChildList.Insert(delta > 0 ? 0 : g.ChildList.Count, a);
        }
        else (list[i], list[j]) = (list[j], list[i]);
        return new HistoryStep(delta > 0 ? "Move layer up" : "Move layer down", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>
    /// Drag and drop in the Layers panel: puts <paramref name="layer"/> into <paramref name="group"/> (null: the top level)
    /// at <paramref name="index"/> (bottom first, counted before the layer leaves its old place) and makes it active.
    /// Null when it would change nothing or can't be done (a group into itself or one of its own groups, or nested
    /// deeper than <see cref="Document.MaxDepth"/>).
    /// </summary>
    public static HistoryStep? MoveTo(Document doc, Layer layer, Layer? group, int index)
    {
        if (!CanMoveInto(doc, layer, group)) return null;
        var from = doc.SiblingsOf(layer);
        var to = doc.ListOf(group);
        int i = from.IndexOf(layer);
        index = Math.Clamp(index, 0, to.Count);
        if (from == to)
        {
            if (index > i) index--;          // the layer's own slot closes up first
            if (index == i) return null;
        }
        var before = doc.CaptureStack();
        from.RemoveAt(i);
        to.Insert(Math.Clamp(index, 0, to.Count), layer);
        if (group != null) group.Collapsed = false;
        doc.ActiveLayer = layer;
        return new HistoryStep(layer.IsGroup ? "Move group" : "Move layer", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Whether <paramref name="layer"/> may go into <paramref name="group"/> (null: the top level) at all.</summary>
    public static bool CanMoveInto(Document doc, Layer layer, Layer? group)
    {
        if (group != null && (!group.IsGroup || group == layer || layer.SelfAndDescendants().Contains(group))) return false;
        int depth = group == null ? 0 : doc.DepthOf(group) + 1;
        return depth + Height(layer) <= Document.MaxDepth;
    }

    /// <summary>How many levels of groups a node brings with it (0 for a layer).</summary>
    private static int Height(Layer l) => l.IsGroup ? 1 + (l.ChildList.Count == 0 ? 0 : l.ChildList.Max(Height)) : 0;

    /// <summary>Puts the active layer (or group) into a new group in its place (Ctrl+G).</summary>
    public static HistoryStep? GroupActive(Document doc)
    {
        var a = doc.ActiveLayer;
        if (doc.DepthOf(a) + 1 + Height(a) > Document.MaxDepth) return null;
        var before = doc.CaptureStack();
        var list = doc.SiblingsOf(a);
        int i = list.IndexOf(a);
        var g = new Layer(NextName(doc, "Group"), isGroup: true);
        list[i] = g;
        g.ChildList.Add(a);
        doc.ActiveLayer = g;
        return new HistoryStep("Group", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Replaces the active group by its contents (Ctrl+Shift+G). The group's opacity, blend mode and mask go.</summary>
    public static HistoryStep? Ungroup(Document doc)
    {
        var g = doc.ActiveLayer;
        if (!g.IsGroup) return null;
        var before = doc.CaptureStack();
        var list = doc.SiblingsOf(g);
        int i = list.IndexOf(g);
        list.RemoveAt(i);
        list.InsertRange(i, g.ChildList);
        var children = g.ChildList.ToList();
        g.ChildList.Clear();
        doc.ActiveLayer = children.Count > 0 ? children[^1] : (list.Count > 0 ? list[Math.Clamp(i - 1, 0, list.Count - 1)] : doc.Layers[^1]);
        return new HistoryStep("Ungroup", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>
    /// Merges the active raster layer into the raster layer below it. The lower layer keeps its name, opacity, blend
    /// mode and mask; the upper one is composited onto it with its own (its mask included). Both must be visible, and the
    /// lower one may not have an active mask (it would suddenly mask the upper layer's pixels too).
    /// </summary>
    public static HistoryStep? MergeDown(Document doc) => CanMergeDown(doc, out _) ? DoMergeDown(doc) : null;

    public static bool CanMergeDown(Document doc, out string why)
    {
        var upper = doc.ActiveLayer;
        var list = doc.SiblingsOf(upper);
        int i = list.IndexOf(upper);
        why = "";
        if (upper.IsGroup) { why = "Merge down works on layers, not groups."; return false; }
        if (i <= 0) { why = "There's no layer below to merge into."; return false; }
        var lower = list[i - 1];
        if (lower.IsGroup) { why = "The layer below is a group: move the layer into it, or merge into a layer."; return false; }
        if (lower.IsAdjustment) { why = "The layer below is an adjustment layer: it has no pixels to merge into."; return false; }
        if (!upper.Visible || !lower.Visible) { why = "Merge down needs both layers visible."; return false; }
        if (lower.HasActiveMask) { why = $"\"{lower.Name}\" has a mask: apply or delete it first."; return false; }
        return true;
    }

    private static HistoryStep DoMergeDown(Document doc)
    {
        var upper = doc.ActiveLayer;
        var list = doc.SiblingsOf(upper);
        var lower = list[list.IndexOf(upper) - 1];
        var before = doc.CaptureStack();
        var changes = new List<TileChange>();
        foreach (var (key, tile) in ReferenceCompositor.MergeTiles(lower, upper))
        {
            var old = lower.Tiles.Get(key);
            lower.Tiles.Set(key, tile);
            changes.Add(new TileChange(lower, key, old, lower.Tiles.Get(key)));
        }
        list.Remove(upper);
        doc.ActiveLayer = lower;
        return new HistoryStep("Merge down", changes, before, doc.CaptureStack());
    }

    /// <summary>
    /// Replaces all layers by one holding the visible image (<paramref name="compositeRgba"/>, RGBA16 straight alpha, from
    /// the GPU). Hidden layers go too: that's what flattening means; undo brings everything back.
    /// </summary>
    public static HistoryStep Flatten(Document doc, ReadOnlySpan<ushort> compositeRgba)
    {
        var before = doc.CaptureStack();
        var flat = new Layer("Flattened");
        Document.LayerFromRgba16(flat.Tiles, doc.Width, doc.Height, compositeRgba);
        doc.RestoreStack(new LayerStackState([flat], [LayerState.Of(flat)], flat.Id, false, doc.Selection, doc.Width, doc.Height));
        return new HistoryStep("Flatten image", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    // ------------------------------------------------------------------ masks

    /// <summary>
    /// Adds a mask to the active layer or group and starts editing it. With a selection, the mask shows exactly the
    /// selection (and hides the rest); without one it shows everything.
    /// </summary>
    public static HistoryStep? AddMask(Document doc)
    {
        var a = doc.ActiveLayer;
        if (a.Mask != null) return null;
        var before = doc.CaptureStack();
        var mask = new LayerMask();
        if (doc.Selection is { } sel)
            for (int ty = 0; ty < doc.TilesY; ty++)
            for (int tx = 0; tx < doc.TilesX; tx++)
            {
                var k = new TileKey(tx, ty);
                var v = sel.Values(k);
                var px = new ushort[Tile.Values];
                for (int i = 0; i < v.Length; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = Px.From8(v[i]); px[i * 4 + 3] = Px.Max; }
                mask.Tiles.Set(k, TileData.Wrap(px));
            }
        a.Mask = mask;
        a.MaskEnabled = true;
        doc.EditMask = true;
        return new HistoryStep(doc.Selection != null ? "Mask from selection" : "Add mask", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Replaces the selection (null = select nothing) as an undoable step.</summary>
    public static HistoryStep? Select(Document doc, Selection? selection, string label)
    {
        if (selection == doc.Selection) return null;
        var before = doc.CaptureStack();
        doc.Selection = selection;
        return new HistoryStep(label, stackBefore: before, stackAfter: doc.CaptureStack());
    }

    public static HistoryStep? DeleteMask(Document doc)
    {
        var a = doc.ActiveLayer;
        if (a.Mask == null) return null;
        var before = doc.CaptureStack();
        a.Mask = null;
        doc.EditMask = false;
        return new HistoryStep("Delete mask", stackBefore: before, stackAfter: doc.CaptureStack());
    }

    /// <summary>Burns the mask into the layer's transparency and removes it (raster layers only).</summary>
    public static HistoryStep? ApplyMask(Document doc)
    {
        var a = doc.ActiveLayer;
        if (a.Mask == null || !a.HasPixels) return null;
        var before = doc.CaptureStack();
        var changes = new List<TileChange>();
        if (a.MaskEnabled)
            foreach (var (key, tile) in ReferenceCompositor.ApplyMask(a))
            {
                var old = a.Tiles.Get(key);
                a.Tiles.Set(key, tile);
                changes.Add(new TileChange(a, key, old, a.Tiles.Get(key)));
            }
        a.Mask = null;
        doc.EditMask = false;
        return new HistoryStep("Apply mask", changes, before, doc.CaptureStack());
    }

    public static HistoryStep? ToggleMaskEnabled(Document doc)
    {
        var a = doc.ActiveLayer;
        if (a.Mask == null) return null;
        return SetProperties(doc, a, a.MaskEnabled ? "Disable mask" : "Enable mask", l => l.MaskEnabled = !l.MaskEnabled);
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
        if (before.SameAs(after)) return null;
        return new HistoryStep(label, stackBefore: before, stackAfter: after) { MergeKey = mergeKey };
    }
}
