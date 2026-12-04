namespace BadPix.Core;

/// <summary>
/// An image being edited. Increment 1 has exactly one raster layer in BGRA8; layers, groups, masks and higher bit depths
/// arrive in increment 2 (docs/ARCHITECTURE.md §13). The model is plain data: no GPU or UI references in here.
/// </summary>
public sealed class Document
{
    /// <summary>Largest canvas edge we accept. Bigger than any camera, small enough to fail early instead of mysteriously.</summary>
    public const int MaxEdge = 30000;

    public Document(int width, int height)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "A canvas needs at least 1×1 pixel.");
        if (width > MaxEdge || height > MaxEdge) throw new ArgumentOutOfRangeException(nameof(width), $"BadPIX handles canvases up to {MaxEdge}×{MaxEdge} pixels.");
        Width = width;
        Height = height;
        History = new History();
    }

    public int Width { get; }
    public int Height { get; }
    public int TilesX => Tile.CountFor(Width);
    public int TilesY => Tile.CountFor(Height);

    /// <summary>The single raster layer (increment 1).</summary>
    public TileSet Layer { get; } = new();

    public History History { get; }

    /// <summary>File this document was opened from or last exported to (null for a new one).</summary>
    public string? FilePath { get; set; }
    public string Title => FilePath != null ? Path.GetFileName(FilePath) : "Untitled";

    public bool Contains(TileKey k) => k.X >= 0 && k.Y >= 0 && k.X < TilesX && k.Y < TilesY;

    /// <summary>A new canvas filled with an opaque colour, or transparent when <paramref name="fill"/> is null.</summary>
    public static Document CreateBlank(int width, int height, (byte R, byte G, byte B)? fill)
    {
        var doc = new Document(width, height);
        if (fill is { } c)
        {
            for (int ty = 0; ty < doc.TilesY; ty++)
            for (int tx = 0; tx < doc.TilesX; tx++)
                doc.Layer.Set(new TileKey(tx, ty), FilledTile(doc, tx, ty, c));
        }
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

    /// <summary>Copies the whole canvas into one BGRA8 straight-alpha buffer (for export and tests).</summary>
    public byte[] ToBgra()
    {
        var dst = new byte[(long)Width * Height * 4 <= int.MaxValue ? Width * Height * 4 : throw new InvalidOperationException("Image too large for a single buffer.")];
        foreach (var (key, tile) in Layer.Tiles)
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

    /// <summary>Builds a document from a BGRA8 straight-alpha buffer (for import).</summary>
    public static Document FromBgra(int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length != width * height * 4) throw new ArgumentException("Buffer size doesn't match the image size.", nameof(bgra));
        var doc = new Document(width, height);
        for (int ty = 0; ty < doc.TilesY; ty++)
        for (int tx = 0; tx < doc.TilesX; tx++)
        {
            int x0 = tx * Tile.Size, y0 = ty * Tile.Size;
            int w = Math.Min(Tile.Size, width - x0), h = Math.Min(Tile.Size, height - y0);
            var px = new byte[Tile.ByteCount];
            for (int y = 0; y < h; y++)
                bgra.Slice(((y0 + y) * width + x0) * 4, w * 4).CopyTo(px.AsSpan(y * Tile.Stride, w * 4));
            doc.Layer.Set(new TileKey(tx, ty), TileData.Wrap(px));
        }
        return doc;
    }

    /// <summary>The straight-alpha BGRA pixel at document coordinates, or transparent outside the canvas.</summary>
    public (byte B, byte G, byte R, byte A) PixelAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return default;
        var tile = Layer.Get(new TileKey(x / Tile.Size, y / Tile.Size));
        if (tile == null) return default;
        int i = (y % Tile.Size) * Tile.Stride + (x % Tile.Size) * 4;
        var p = tile.Pixels;
        return (p[i], p[i + 1], p[i + 2], p[i + 3]);
    }
}
