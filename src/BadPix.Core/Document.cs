namespace BadPix.Core;

/// <summary>
/// An image being edited: a tree of layers and groups, bottom first at every level (BGRA8). The model is plain data:
/// no GPU or UI references in here.
/// </summary>
public sealed class Document
{
    /// <summary>Largest canvas edge we accept. Bigger than any camera, small enough to fail early instead of mysteriously.</summary>
    public const int MaxEdge = 30000;

    private readonly List<Layer> _layers = [];

    public Document(int width, int height)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "A canvas needs at least 1×1 pixel.");
        if (width > MaxEdge || height > MaxEdge) throw new ArgumentOutOfRangeException(nameof(width), $"BadPIX handles canvases up to {MaxEdge}×{MaxEdge} pixels.");
        Width = width;
        Height = height;
        History = new History();
    }

    /// <summary>Stable identity (autosave files are named after it).</summary>
    public Guid Id { get; init; } = Guid.NewGuid();
    /// <summary>Canvas size. Changes only through crop / canvas size / image size / rotate (undoable).</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int TilesX => Tile.CountFor(Width);
    public int TilesY => Tile.CountFor(Height);

    /// <summary>Most groups inside groups we allow (the GPU compositor keeps a stack this deep).</summary>
    public const int MaxDepth = 8;

    /// <summary>The top-level layers and groups, bottom first.</summary>
    public IReadOnlyList<Layer> Layers => _layers;

    /// <summary>Every layer and group, depth first (a group before its children).</summary>
    public IEnumerable<Layer> AllLayers() => _layers.SelectMany(l => l.SelfAndDescendants());

    /// <summary>The layer (or group) brushes and layer commands work on. Never null while the document has layers.</summary>
    public Layer ActiveLayer
    {
        get => _active ?? _layers[^1];
        set
        {
            if (!AllLayers().Contains(value)) throw new ArgumentException("That layer isn't in this document.");
            if (_active != value) EditMask = false;
            _active = value;
            ActiveLayerChanged?.Invoke();
        }
    }
    private Layer? _active;

    /// <summary>
    /// True while brushes paint into the active layer's mask instead of its pixels. Always true on an adjustment layer
    /// with a mask: there's nothing else to paint on.
    /// </summary>
    public bool EditMask
    {
        get => _active?.Mask != null && (_editMask || _active.IsAdjustment);
        set => _editMask = value;
    }
    private bool _editMask;

    /// <summary>The group containing <paramref name="l"/>, or null at the top level.</summary>
    public Layer? ParentOf(Layer l) => AllLayers().FirstOrDefault(g => g.ChildList.Contains(l));

    /// <summary>The list <paramref name="l"/> sits in (its group's children, or the top level).</summary>
    internal List<Layer> SiblingsOf(Layer l) => ParentOf(l)?.ChildList ?? _layers;
    /// <summary>A group's children, or the top level for null (bottom first).</summary>
    internal List<Layer> ListOf(Layer? group) => group?.ChildList ?? _layers;

    /// <summary>How many groups contain <paramref name="l"/> (0 at the top level).</summary>
    public int DepthOf(Layer l)
    {
        int d = 0;
        for (var p = ParentOf(l); p != null; p = ParentOf(p)) d++;
        return d;
    }

    /// <summary>Visible on screen: itself and every group around it visible.</summary>
    public bool IsEffectivelyVisible(Layer l)
    {
        for (Layer? x = l; x != null; x = ParentOf(x)) if (!x.Visible) return false;
        return true;
    }

    public event Action? ActiveLayerChanged;

    public History History { get; }

    /// <summary>The .badpix file this document lives in (null until saved).</summary>
    public string? ProjectPath { get; set; }
    /// <summary>The image file it was opened from or last exported to (for the export dialog's suggestions).</summary>
    public string? ImagePath { get; set; }
    public string Title => Path.GetFileName(ProjectPath ?? ImagePath) is { Length: > 0 } n ? n : "Untitled";

    public bool Contains(TileKey k) => k.X >= 0 && k.Y >= 0 && k.X < TilesX && k.Y < TilesY;

    /// <summary>
    /// How far layers keep pixels beyond the canvas: one canvas size past each edge (whole tiles). Moving or
    /// transforming a layer partly off the canvas keeps what sticks out (within this), so it can be moved back.
    /// Crop, canvas size, image size and rotating the canvas start from the visible canvas and drop the rest.
    /// </summary>
    public PixelRect Reach => new(-TilesX * Tile.Size, -TilesY * Tile.Size, 2 * TilesX * Tile.Size, 2 * TilesY * Tile.Size);

    /// <summary>Tile keys a layer may hold (see <see cref="Reach"/>).</summary>
    public bool InReach(TileKey k) => k.X >= -TilesX && k.Y >= -TilesY && k.X < 2 * TilesX && k.Y < 2 * TilesY;

    /// <summary>Position of <paramref name="l"/> among its siblings (0 = bottom).</summary>
    public int IndexOf(Layer l) => SiblingsOf(l).IndexOf(l);

    // ------------------------------------------------------------------ structure (used by LayerOps and undo)

    /// <summary>What is selected (null = nothing: tools then work on the whole canvas).</summary>
    public Selection? Selection { get; set; }

    /// <summary>
    /// The colour space the pixels are stored in (an opened photo keeps its own; new canvases are sRGB). The display
    /// converts from it to the monitor, exports embed it. Undoable state (assign / convert).
    /// </summary>
    public ColorProfile Profile { get; set; } = ColorProfile.Srgb;

    public LayerStackState CaptureStack() =>
        new(_layers.ToList(), AllLayers().Select(LayerState.Of).ToList(), ActiveLayer.Id, EditMask, Selection, Width, Height, Profile);

    public void RestoreStack(LayerStackState s)
    {
        _layers.Clear();
        _layers.AddRange(s.Root);
        foreach (var ls in s.Nodes) ls.ApplyTo(ls.Layer);
        _active = AllLayers().FirstOrDefault(l => l.Id == s.ActiveId) ?? _layers.LastOrDefault();
        _editMask = s.EditMask;
        Selection = s.Selection;
        if (s.Width > 0 && s.Height > 0) { Width = s.Width; Height = s.Height; }
        if (s.Profile != null) Profile = s.Profile;
        ActiveLayerChanged?.Invoke();
    }

    /// <summary>Sets the canvas size without recording history (canvas operations record it in their step).</summary>
    internal void SetSizeRaw(int width, int height)
    {
        if (width < 1 || height < 1 || width > MaxEdge || height > MaxEdge)
            throw new ArgumentOutOfRangeException(nameof(width), $"A canvas must be 1 to {MaxEdge} pixels on each side.");
        Width = width;
        Height = height;
    }

    /// <summary>Adds a layer at the top level without recording history (building documents, loading files).</summary>
    public void AddLayerRaw(Layer l, int? index = null)
    {
        _layers.Insert(index ?? _layers.Count, l);
        _active ??= l;
    }

    /// <summary>Adds a layer inside a group without recording history (loading files).</summary>
    public static void AddChildRaw(Layer group, Layer child)
    {
        if (!group.IsGroup) throw new ArgumentException("Only groups have children.");
        group.ChildList.Add(child);
    }

    // ------------------------------------------------------------------ creation & pixels

    /// <summary>A new canvas with one layer: filled with an opaque colour, or transparent when <paramref name="fill"/> is null.</summary>
    public static Document CreateBlank(int width, int height, (byte R, byte G, byte B)? fill)
    {
        var doc = new Document(width, height);
        var layer = new Layer(fill != null ? "Background" : "Layer 1");
        if (fill is { } c)
        {
            for (int ty = 0; ty < doc.TilesY; ty++)
            for (int tx = 0; tx < doc.TilesX; tx++)
                layer.Tiles.Set(new TileKey(tx, ty), FilledTile(doc, tx, ty, c));
        }
        doc.AddLayerRaw(layer);
        return doc;
    }

    // Tiles on the right/bottom edge stick out past the canvas: only the part inside is filled, so the canvas edge is exact.
    private static TileData FilledTile(Document doc, int tx, int ty, (byte R, byte G, byte B) c)
    {
        ushort r = Px.From8(c.R), g = Px.From8(c.G), b = Px.From8(c.B);
        int w = Math.Min(Tile.Size, doc.Width - tx * Tile.Size), h = Math.Min(Tile.Size, doc.Height - ty * Tile.Size);
        if (w == Tile.Size && h == Tile.Size) return TileData.Solid(r, g, b, Px.Max);
        var px = new ushort[Tile.Values];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = Tile.Index(x, y);
            px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = Px.Max;
        }
        return TileData.Wrap(px);
    }

    /// <summary>Builds a one-layer document from an 8-bit BGRA straight-alpha buffer (import, tests).</summary>
    public static Document FromBgra(int width, int height, ReadOnlySpan<byte> bgra, string layerName = "Layer 1")
    {
        var doc = new Document(width, height);
        var layer = new Layer(layerName);
        LayerFromBgra(layer.Tiles, width, height, bgra);
        doc.AddLayerRaw(layer);
        return doc;
    }

    /// <summary>Builds a one-layer document from a 16-bit RGBA straight-alpha buffer (import).</summary>
    public static Document FromRgba16(int width, int height, ReadOnlySpan<ushort> rgba, string layerName = "Layer 1")
    {
        var doc = new Document(width, height);
        var layer = new Layer(layerName);
        LayerFromRgba16(layer.Tiles, width, height, rgba);
        doc.AddLayerRaw(layer);
        return doc;
    }

    /// <summary>Fills a tile set from an 8-bit BGRA buffer (each value expanded exactly to 16 bits).</summary>
    public static void LayerFromBgra(TileSet tiles, int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length != width * height * 4) throw new ArgumentException("Buffer size doesn't match the image size.", nameof(bgra));
        var rgba = new ushort[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = Px.From8(bgra[i + 2]); rgba[i + 1] = Px.From8(bgra[i + 1]); rgba[i + 2] = Px.From8(bgra[i]); rgba[i + 3] = Px.From8(bgra[i + 3]);
        }
        LayerFromRgba16(tiles, width, height, rgba);
    }

    /// <summary>Fills a tile set from a 16-bit RGBA buffer.</summary>
    public static void LayerFromRgba16(TileSet tiles, int width, int height, ReadOnlySpan<ushort> rgba)
    {
        if (rgba.Length != width * height * 4) throw new ArgumentException("Buffer size doesn't match the image size.", nameof(rgba));
        int tilesX = Tile.CountFor(width), tilesY = Tile.CountFor(height);
        for (int ty = 0; ty < tilesY; ty++)
        for (int tx = 0; tx < tilesX; tx++)
        {
            int x0 = tx * Tile.Size, y0 = ty * Tile.Size;
            int w = Math.Min(Tile.Size, width - x0), h = Math.Min(Tile.Size, height - y0);
            var px = new ushort[Tile.Values];
            for (int y = 0; y < h; y++)
                rgba.Slice(((y0 + y) * width + x0) * 4, w * 4).CopyTo(px.AsSpan(y * Tile.RowValues, w * 4));
            tiles.Set(new TileKey(tx, ty), TileData.Wrap(px));
        }
    }

    /// <summary>One layer's pixels as a single 16-bit RGBA buffer (the canvas only).</summary>
    public ushort[] LayerToRgba16(Layer layer)
    {
        var dst = new ushort[CheckedBufferSize()];
        foreach (var (key, tile) in layer.Tiles.Tiles)
        {
            if (key.X < 0 || key.Y < 0) continue;  // beyond the canvas: not part of the picture
            int x0 = key.X * Tile.Size, y0 = key.Y * Tile.Size;
            int w = Math.Min(Tile.Size, Width - x0), h = Math.Min(Tile.Size, Height - y0);
            if (w <= 0 || h <= 0) continue;
            var src = tile.Values;
            for (int y = 0; y < h; y++)
                src.Slice(y * Tile.RowValues, w * 4).CopyTo(dst.AsSpan(((y0 + y) * Width + x0) * 4, w * 4));
        }
        return dst;
    }

    /// <summary>The visible image (all layers composited) as 8-bit BGRA, by the CPU reference (tests, small jobs).</summary>
    public byte[] ToBgra() => ReferenceCompositor.Composite(this);

    /// <summary>The visible image as 16-bit RGBA, by the CPU reference.</summary>
    public ushort[] ToRgba16() => ReferenceCompositor.Composite16(this);

    /// <summary>The layers that have pixels (no groups), depth first.</summary>
    public IEnumerable<Layer> RasterLayers() => AllLayers().Where(l => l.HasPixels);

    /// <summary>Values in a whole-canvas buffer (4 per pixel), if that fits in one array.</summary>
    internal int CheckedBufferSize() =>
        (long)Width * Height * 4 <= int.MaxValue ? Width * Height * 4 : throw new InvalidOperationException("Image too large for a single buffer.");

    /// <summary>
    /// A layer's straight-alpha pixel at document coordinates (also beyond the canvas), 16-bit RGBA; transparent where it
    /// has none.
    /// </summary>
    public static (ushort R, ushort G, ushort B, ushort A) Pixel16(Layer layer, int x, int y)
    {
        int tx = Tile.Of(x), ty = Tile.Of(y);
        var tile = layer.Tiles.Get(new TileKey(tx, ty));
        if (tile == null) return default;
        int i = Tile.Index(x - tx * Tile.Size, y - ty * Tile.Size);
        var p = tile.Values;
        return (p[i], p[i + 1], p[i + 2], p[i + 3]);
    }

    /// <summary>The same as 0..1 floats.</summary>
    public static (float R, float G, float B, float A) PixelF(Layer layer, int x, int y)
    {
        var (r, g, b, a) = Pixel16(layer, x, y);
        return (Px.F(r), Px.F(g), Px.F(b), Px.F(a));
    }

    /// <summary>
    /// The layer whose pixels you see at a document point: the topmost visible raster layer (inside visible groups) with
    /// something there (alpha, opacity and mask all above zero). Null when there's nothing. The move tool picks with it.
    /// </summary>
    public Layer? LayerAt(int x, int y)
    {
        Layer? Find(IReadOnlyList<Layer> list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var l = list[i];
                if (!l.Visible || l.Opacity <= 0) continue;
                if (l.HasActiveMask && l.Mask!.Value(x, y) <= 0) continue;
                if (l.IsGroup) { if (Find(l.Children) is { } hit) return hit; continue; }
                if (l.HasPixels && Pixel16(l, x, y).A > 0) return l;
            }
            return null;
        }
        return Find(_layers);
    }

    /// <summary>The visible (composited) colour at document coordinates, 0..1 straight alpha (transparent outside).</summary>
    public (float R, float G, float B, float A) ColorAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return default;
        return ReferenceCompositor.Pixel(this, x, y);
    }
}
