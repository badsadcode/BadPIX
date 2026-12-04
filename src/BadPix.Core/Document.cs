namespace BadPix.Core;

/// <summary>
/// An image being edited: a stack of raster layers, bottom first (increment 2a: BGRA8, no groups or masks yet).
/// The model is plain data: no GPU or UI references in here.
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
    public int Width { get; }
    public int Height { get; }
    public int TilesX => Tile.CountFor(Width);
    public int TilesY => Tile.CountFor(Height);

    /// <summary>The layers, bottom first.</summary>
    public IReadOnlyList<Layer> Layers => _layers;

    /// <summary>The layer brushes paint on. Never null while the document has layers.</summary>
    public Layer ActiveLayer
    {
        get => _active ?? _layers[^1];
        set
        {
            if (!_layers.Contains(value)) throw new ArgumentException("That layer isn't in this document.");
            _active = value;
            ActiveLayerChanged?.Invoke();
        }
    }
    private Layer? _active;

    public event Action? ActiveLayerChanged;

    public History History { get; }

    /// <summary>The .badpix file this document lives in (null until saved).</summary>
    public string? ProjectPath { get; set; }
    /// <summary>The image file it was opened from or last exported to (for the export dialog's suggestions).</summary>
    public string? ImagePath { get; set; }
    public string Title => Path.GetFileName(ProjectPath ?? ImagePath) is { Length: > 0 } n ? n : "Untitled";

    public bool Contains(TileKey k) => k.X >= 0 && k.Y >= 0 && k.X < TilesX && k.Y < TilesY;

    public int IndexOf(Layer l) => _layers.IndexOf(l);

    // ------------------------------------------------------------------ structure (used by LayerOps and undo)

    public LayerStackState CaptureStack() => new(_layers.Select(LayerState.Of).ToList(), ActiveLayer.Id);

    public void RestoreStack(LayerStackState s)
    {
        _layers.Clear();
        foreach (var ls in s.Layers) { ls.ApplyTo(ls.Layer); _layers.Add(ls.Layer); }
        _active = _layers.FirstOrDefault(l => l.Id == s.ActiveId) ?? _layers.LastOrDefault();
        ActiveLayerChanged?.Invoke();
    }

    /// <summary>Adds a layer without recording history (building documents, loading files).</summary>
    public void AddLayerRaw(Layer l, int? index = null)
    {
        _layers.Insert(index ?? _layers.Count, l);
        _active ??= l;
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
        int w = Math.Min(Tile.Size, doc.Width - tx * Tile.Size), h = Math.Min(Tile.Size, doc.Height - ty * Tile.Size);
        if (w == Tile.Size && h == Tile.Size) return TileData.Solid(c.B, c.G, c.R, 255);
        var px = new byte[Tile.ByteCount];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * Tile.Stride + x * 4;
            px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255;
        }
        return TileData.Wrap(px);
    }

    /// <summary>Builds a one-layer document from a BGRA8 straight-alpha buffer (for import).</summary>
    public static Document FromBgra(int width, int height, ReadOnlySpan<byte> bgra, string layerName = "Layer 1")
    {
        var doc = new Document(width, height);
        var layer = new Layer(layerName);
        LayerFromBgra(layer.Tiles, width, height, bgra);
        doc.AddLayerRaw(layer);
        return doc;
    }

    public static void LayerFromBgra(TileSet tiles, int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length != width * height * 4) throw new ArgumentException("Buffer size doesn't match the image size.", nameof(bgra));
        int tilesX = Tile.CountFor(width), tilesY = Tile.CountFor(height);
        for (int ty = 0; ty < tilesY; ty++)
        for (int tx = 0; tx < tilesX; tx++)
        {
            int x0 = tx * Tile.Size, y0 = ty * Tile.Size;
            int w = Math.Min(Tile.Size, width - x0), h = Math.Min(Tile.Size, height - y0);
            var px = new byte[Tile.ByteCount];
            for (int y = 0; y < h; y++)
                bgra.Slice(((y0 + y) * width + x0) * 4, w * 4).CopyTo(px.AsSpan(y * Tile.Stride, w * 4));
            tiles.Set(new TileKey(tx, ty), TileData.Wrap(px));
        }
    }

    /// <summary>One layer's pixels as a single BGRA8 straight-alpha buffer.</summary>
    public byte[] LayerToBgra(Layer layer)
    {
        var dst = new byte[CheckedBufferSize()];
        foreach (var (key, tile) in layer.Tiles.Tiles)
        {
            int x0 = key.X * Tile.Size, y0 = key.Y * Tile.Size;
            int w = Math.Min(Tile.Size, Width - x0), h = Math.Min(Tile.Size, Height - y0);
            if (w <= 0 || h <= 0) continue;
            var src = tile.Pixels;
            for (int y = 0; y < h; y++)
                src.Slice(y * Tile.Stride, w * 4).CopyTo(dst.AsSpan(((y0 + y) * Width + x0) * 4, w * 4));
        }
        return dst;
    }

    /// <summary>The visible image (all layers composited) as one BGRA8 straight-alpha buffer, by the CPU reference.</summary>
    public byte[] ToBgra() => ReferenceCompositor.Composite(this);

    internal int CheckedBufferSize() =>
        (long)Width * Height * 4 <= int.MaxValue ? Width * Height * 4 : throw new InvalidOperationException("Image too large for a single buffer.");

    /// <summary>A layer's straight-alpha BGRA pixel, or transparent outside the canvas.</summary>
    public static (byte B, byte G, byte R, byte A) PixelOf(Layer layer, int x, int y)
    {
        var tile = layer.Tiles.Get(new TileKey(x / Tile.Size, y / Tile.Size));
        if (tile == null) return default;
        int i = (y % Tile.Size) * Tile.Stride + (x % Tile.Size) * 4;
        var p = tile.Pixels;
        return (p[i], p[i + 1], p[i + 2], p[i + 3]);
    }

    /// <summary>The visible (composited) straight-alpha BGRA pixel at document coordinates.</summary>
    public (byte B, byte G, byte R, byte A) PixelAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return default;
        return ReferenceCompositor.Pixel(this, x, y);
    }
}
