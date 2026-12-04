namespace BadPix.Core;

/// <summary>Where the old image sits when the canvas grows or shrinks (canvas size).</summary>
public enum Anchor { TopLeft, Top, TopRight, Left, Center, Right, BottomLeft, Bottom, BottomRight }

public enum CanvasTurn { Rotate90Right, Rotate90Left, Rotate180, FlipHorizontal, FlipVertical }

/// <summary>
/// Whole-image geometry: crop, canvas size, image size, rotate / flip the canvas. Each is one undoable step that holds
/// every changed tile of every layer and mask plus the old and new size, so undo restores the image exactly.
/// CPU (whole-layer buffers for resize/rotate: fine to 4K, heavy at 8K+).
/// </summary>
public static class CanvasOps
{
    /// <summary>Applies new tile maps (complete replacements per tile set) and the new size as one step.</summary>
    private static HistoryStep Rebuild(Document doc, string label, int newW, int newH,
        Func<TileSet, Dictionary<TileKey, TileData?>> perSet, Func<Selection?, Selection?> perSelection)
    {
        var before = doc.CaptureStack();
        var changes = new List<TileChange>();
        void Do(Layer l, TileSet set, bool mask)
        {
            var fresh = perSet(set);
            var keys = set.Tiles.Select(t => t.Key).Union(fresh.Keys).ToList();
            var olds = keys.ToDictionary(k => k, set.Get);
            foreach (var k in keys) set.Set(k, null);
            foreach (var (k, t) in fresh) set.Set(k, t);
            foreach (var k in keys)
            {
                var now = set.Get(k);
                if (now != olds[k]) changes.Add(new TileChange(l, k, olds[k], now, mask));
            }
        }
        // Compute everything from the old size first, then switch the size.
        var jobs = new List<(Layer L, TileSet S, bool M)>();
        foreach (var l in doc.AllLayers())
        {
            if (l.HasPixels) jobs.Add((l, l.Tiles, false));
            if (l.Mask != null) jobs.Add((l, l.Mask.Tiles, true));
        }
        foreach (var (l, s, m) in jobs) Do(l, s, m);
        var sel = perSelection(doc.Selection);
        doc.SetSizeRaw(newW, newH);
        doc.Selection = sel;
        return new HistoryStep(label, changes, before, doc.CaptureStack());
    }

    /// <summary>
    /// Keeps the rectangle (x, y, w, h) of the image as the new canvas; everything outside it is dropped. Growing the
    /// canvas shows layer pixels that were kept beyond the old edge; elsewhere it's transparent (masks: white, shows).
    /// </summary>
    public static HistoryStep Crop(Document doc, int x, int y, int w, int h, string label = "Crop")
    {
        int oldW = doc.Width, oldH = doc.Height;
        var reach = doc.Reach;   // pixels beyond the old canvas edge come back into view when the canvas grows over them
        var move = Homography.Translation(-x, -y);
        return Rebuild(doc, label, w, h,
            set => Resample.Transform(set, reach, move, PixelRect.Canvas(w, h)),
            sel => sel?.Transformed(move, w, h));
    }

    /// <summary>Crops to the selection's bounding box (null when nothing is selected).</summary>
    public static HistoryStep? CropToSelection(Document doc)
    {
        if (doc.Selection?.Bounds() is not { } b) return null;
        return Crop(doc, b.X0, b.Y0, b.X1 - b.X0 + 1, b.Y1 - b.Y0 + 1, "Crop to selection");
    }

    /// <summary>Changes the canvas size without scaling the image: it sits at <paramref name="anchor"/>.</summary>
    public static HistoryStep? CanvasSize(Document doc, int w, int h, Anchor anchor)
    {
        if (w == doc.Width && h == doc.Height) return null;
        int col = (int)anchor % 3, row = (int)anchor / 3;
        int x = col switch { 0 => 0, 1 => (doc.Width - w) / 2, _ => doc.Width - w };
        int y = row switch { 0 => 0, 1 => (doc.Height - h) / 2, _ => doc.Height - h };
        return Crop(doc, x, y, w, h, "Canvas size");
    }

    /// <summary>Scales the whole image (every layer, mask and the selection) to a new size.</summary>
    public static HistoryStep? ImageSize(Document doc, int w, int h)
    {
        if (w == doc.Width && h == doc.Height) return null;
        int oldW = doc.Width, oldH = doc.Height;
        return Rebuild(doc, "Image size", w, h,
            set => Resample.FromBuffer(Resample.Resize(Resample.ToBuffer(set, oldW, oldH), oldW, oldH, w, h), w, h, set.WhiteByDefault),
            sel => sel == null ? null : Selection.FromAlpha(
                Resample.FromBuffer(Resample.Resize(Resample.ToBuffer(sel.TileSet, oldW, oldH), oldW, oldH, w, h), w, h, false), w, h));
    }

    /// <summary>Turns or mirrors the whole canvas (exact: no resampling).</summary>
    public static HistoryStep Turn(Document doc, CanvasTurn turn)
    {
        int w = doc.Width, h = doc.Height;
        bool swap = turn is CanvasTurn.Rotate90Right or CanvasTurn.Rotate90Left;
        int nw = swap ? h : w, nh = swap ? w : h;
        byte[] Permute(byte[] src)
        {
            var dst = new byte[src.Length];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (nx, ny) = turn switch
                {
                    CanvasTurn.Rotate90Right => (h - 1 - y, x),
                    CanvasTurn.Rotate90Left => (y, w - 1 - x),
                    CanvasTurn.Rotate180 => (w - 1 - x, h - 1 - y),
                    CanvasTurn.FlipHorizontal => (w - 1 - x, y),
                    _ => (x, h - 1 - y),
                };
                Buffer.BlockCopy(src, (y * w + x) * 4, dst, (ny * nw + nx) * 4, 4);
            }
            return dst;
        }
        string label = turn switch
        {
            CanvasTurn.Rotate90Right => "Rotate canvas 90° right",
            CanvasTurn.Rotate90Left => "Rotate canvas 90° left",
            CanvasTurn.Rotate180 => "Rotate canvas 180°",
            CanvasTurn.FlipHorizontal => "Flip canvas horizontally",
            _ => "Flip canvas vertically",
        };
        return Rebuild(doc, label, nw, nh,
            set => Resample.FromBuffer(Permute(Resample.ToBuffer(set, w, h)), nw, nh, set.WhiteByDefault),
            sel => sel == null ? null : Selection.FromAlpha(Resample.FromBuffer(Permute(Resample.ToBuffer(sel.TileSet, w, h)), nw, nh, false), nw, nh));
    }
}

/// <summary>
/// Moving and transforming layers (free transform), and floating selected pixels: lift them out of the layer, transform
/// them, drop them back. The live preview runs on the GPU with the same sampling; committing resamples here (CPU).
/// </summary>
public static class TransformOps
{
    /// <summary>The raster layers a transform of <paramref name="node"/> moves (a group moves everything inside).</summary>
    public static List<Layer> Targets(Layer node) => node.SelfAndDescendants().Where(l => l.HasPixels).ToList();

    /// <summary>Area the transform handles go around: the layers' content, off-canvas parts included (null if empty).</summary>
    public static (int X0, int Y0, int X1, int Y1)? ContentBounds(Document doc, IEnumerable<Layer> layers)
    {
        (int X0, int Y0, int X1, int Y1)? box = null;
        foreach (var l in layers)
            if (Resample.OpaqueBounds(l.Tiles, doc.Reach) is { } b)
                box = box is { } a ? (Math.Min(a.X0, b.X0), Math.Min(a.Y0, b.Y0), Math.Max(a.X1, b.X1), Math.Max(a.Y1, b.Y1)) : b;
        return box;
    }

    /// <summary>
    /// Transforms layers (pixels and masks) and, when <paramref name="moveSelection"/>, the selection with them.
    /// One undoable step.
    /// </summary>
    public static HistoryStep Transform(Document doc, IReadOnlyList<Layer> layers, Homography transform, string label, bool moveSelection)
    {
        var before = doc.CaptureStack();
        var changes = new List<TileChange>();
        foreach (var l in layers)
        {
            Apply(doc, l, l.Tiles, false, transform, changes);
            if (l.Mask != null) Apply(doc, l, l.Mask.Tiles, true, transform, changes);
        }
        if (moveSelection && doc.Selection != null) doc.Selection = doc.Selection.Transformed(transform, doc.Width, doc.Height);
        return new HistoryStep(label, changes, before, doc.CaptureStack());
    }

    private static void Apply(Document doc, Layer l, TileSet set, bool mask, Homography transform, List<TileChange> changes)
    {
        var fresh = Resample.Transform(set, doc.Reach, transform, doc.Reach);   // what goes off the canvas is kept
        var keys = set.Tiles.Select(t => t.Key).Union(fresh.Keys).ToList();
        var olds = keys.ToDictionary(k => k, set.Get);
        foreach (var k in keys) set.Set(k, null);
        foreach (var (k, t) in fresh) set.Set(k, t);
        foreach (var k in keys)
        {
            var now = set.Get(k);
            if (now != olds[k]) changes.Add(new TileChange(l, k, olds[k], now, mask));
        }
    }

    /// <summary>Selected pixels lifted out of their layer, waiting to be transformed and dropped back.</summary>
    public sealed class Floating
    {
        internal Floating(Layer source, Layer layer, List<TileChange> lift, LayerStackState before)
        {
            Source = source; Layer = layer; LiftList = lift; Before = before;
        }
        public Layer Source { get; }
        /// <summary>A temporary layer just above the source, holding the lifted pixels (not in the undo history).</summary>
        public Layer Layer { get; }
        /// <summary>The source tiles the lift changed (the GPU copy needs them too).</summary>
        public IReadOnlyList<TileChange> Lift => LiftList;
        internal List<TileChange> LiftList { get; }
        internal LayerStackState Before { get; }
    }

    /// <summary>
    /// Lifts the selected pixels of <paramref name="source"/> into a temporary layer above it and clears them from the
    /// source (partly selected pixels split between both). Not recorded: <see cref="Drop"/> or <see cref="Cancel"/> ends it.
    /// </summary>
    public static Floating? Lift(Document doc, Layer source)
    {
        if (doc.Selection is not { } sel || !source.HasPixels) return null;
        var before = doc.CaptureStack();
        var floating = new Layer(source.Name + " (moving)") { Blend = source.Blend, Opacity = source.Opacity };
        var lift = new List<TileChange>();
        foreach (var (k, _) in sel.Tiles)
        {
            if (source.Tiles.Get(k) is not { } tile) continue;
            var v = sel.Values(k);
            var up = new byte[Tile.ByteCount];
            var down = tile.Pixels.ToArray();
            tile.Pixels.CopyTo(up);
            for (int i = 0; i < v.Length; i++)
            {
                int a = tile.Pixels[i * 4 + 3];
                up[i * 4 + 3] = (byte)((a * v[i] + 127) / 255);
                down[i * 4 + 3] = (byte)((a * (255 - v[i]) + 127) / 255);
            }
            floating.Tiles.Set(k, TileData.Wrap(up));
            source.Tiles.Set(k, TileData.Wrap(down));
            lift.Add(new TileChange(source, k, tile, source.Tiles.Get(k)));
        }
        var list = doc.SiblingsOf(source);
        list.Insert(list.IndexOf(source) + 1, floating);
        return new Floating(source, floating, lift, before);
    }

    /// <summary>
    /// Puts transformed floating pixels back into their layer (composited normally on top of what's left there),
    /// moves the selection along, removes the temporary layer. One undoable step from before the lift.
    /// </summary>
    public static HistoryStep Drop(Document doc, Floating f, Homography transform, string label)
    {
        var moved = Resample.Transform(f.Layer.Tiles, doc.Reach, transform, doc.Reach);
        var original = f.LiftList.ToDictionary(c => c.Key, c => c.Before);       // tiles the lift changed: as they were before it
        var preDrop = moved.Keys.ToDictionary(k => k, f.Source.Tiles.Get);    // the rest were untouched by the lift
        var changes = new List<TileChange>();
        foreach (var (k, up) in moved)
        {
            if (up == null) continue;
            var low = f.Source.Tiles.Get(k);
            var px = new byte[Tile.ByteCount];
            low?.Pixels.CopyTo(px);
            var u = up.Pixels;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (u[i + 3] == 0) continue;
                var o = BlendMath.Over((px[i + 2] / 255f, px[i + 1] / 255f, px[i] / 255f, px[i + 3] / 255f),
                    (u[i + 2] / 255f, u[i + 1] / 255f, u[i] / 255f, u[i + 3] / 255f), BlendMode.Normal, 1);
                px[i] = BrushMath.ToByte(o.B); px[i + 1] = BrushMath.ToByte(o.G); px[i + 2] = BrushMath.ToByte(o.R); px[i + 3] = BrushMath.ToByte(o.A);
            }
            f.Source.Tiles.Set(k, TileData.Wrap(px));
        }
        // One change per tile, from the state before lifting to now.
        foreach (var k in original.Keys.Union(moved.Keys))
        {
            var before = original.TryGetValue(k, out var b) ? b : preDrop[k];
            var now = f.Source.Tiles.Get(k);
            if (before != now) changes.Add(new TileChange(f.Source, k, before, now));
        }
        doc.SiblingsOf(f.Layer).Remove(f.Layer);
        if (doc.Selection != null) doc.Selection = doc.Selection.Transformed(transform, doc.Width, doc.Height);
        doc.ActiveLayer = f.Source;
        return new HistoryStep(label, changes, f.Before, doc.CaptureStack());
    }

    /// <summary>Gives up on a floating selection: everything back as before the lift.</summary>
    public static void Cancel(Document doc, Floating f)
    {
        foreach (var c in f.LiftList) f.Source.Tiles.Set(c.Key, c.Before);
        doc.SiblingsOf(f.Layer).Remove(f.Layer);
        doc.ActiveLayer = f.Source;
    }
}

/// <summary>Colour profile changes, as undoable steps (Image › Colour profile).</summary>
public static class ProfileOps
{
    /// <summary>
    /// Converts every layer's pixels to <paramref name="target"/> so the picture looks the same, and makes it the
    /// document's profile. Masks are greys, not colours: untouched. Null when nothing would change.
    /// </summary>
    public static HistoryStep? Convert(Document doc, ColorProfile target)
    {
        if (ReferenceEquals(doc.Profile, target)) return null;
        var before = doc.CaptureStack();
        var t = new ColorTransform(doc.Profile, target);
        var changes = new List<TileChange>();
        if (!t.IsIdentity)
            foreach (var l in doc.AllLayers().Where(l => l.HasPixels))
                foreach (var (k, tile) in l.Tiles.Tiles.ToList())
                {
                    l.Tiles.Set(k, t.ApplyTile(tile));
                    changes.Add(new TileChange(l, k, tile, l.Tiles.Get(k)));
                }
        doc.Profile = target;
        return new HistoryStep("Convert to " + target.Name, changes, before, doc.CaptureStack());
    }

    /// <summary>
    /// Says the pixels are in <paramref name="target"/> without changing them: the picture looks different. For files
    /// that were saved without (or with the wrong) profile.
    /// </summary>
    public static HistoryStep? Assign(Document doc, ColorProfile target)
    {
        if (ReferenceEquals(doc.Profile, target)) return null;
        var before = doc.CaptureStack();
        doc.Profile = target;
        return new HistoryStep("Assign " + target.Name, stackBefore: before, stackAfter: doc.CaptureStack());
    }
}
