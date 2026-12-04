namespace BadPix.Core;

/// <summary>How a new selection shape combines with the existing selection.</summary>
public enum SelectionMode { Replace, Add, Subtract, Intersect }

/// <summary>
/// A selection: how much of each pixel is selected, 0..255 (soft edges and feathering are partial values). Immutable:
/// every change makes a new Selection (sharing unchanged tiles), so undo just keeps references.
///
/// Stored as BGRA tiles with B = G = R = A = the value, so that "missing tile = transparent = not selected" and the
/// usual tile machinery (sparse storage, dropping empty tiles) work unchanged.
/// </summary>
public sealed class Selection
{
    private readonly TileSet _tiles;

    internal Selection(TileSet tiles, int width, int height)
    {
        _tiles = tiles;
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }
    public IEnumerable<KeyValuePair<TileKey, TileData>> Tiles => _tiles.Tiles;
    public TileData? Get(TileKey k) => _tiles.Get(k);
    public bool IsEmpty => _tiles.Count == 0;

    /// <summary>Selected amount 0..255 at document coordinates (0 outside the canvas).</summary>
    public byte ValueAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return 0;
        var t = _tiles.Get(new TileKey(x / Tile.Size, y / Tile.Size));
        return t == null ? (byte)0 : Px.To8(t.Values[Tile.Index(x % Tile.Size, y % Tile.Size) + 3]);
    }

    /// <summary>Bounding box of everything selected (inclusive pixel coordinates), or null when nothing is.</summary>
    public (int X0, int Y0, int X1, int Y1)? Bounds()
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        foreach (var (k, t) in _tiles.Tiles)
        {
            var p = t.Values;
            for (int y = 0; y < Tile.Size; y++)
            for (int x = 0; x < Tile.Size; x++)
            {
                if (Px.To8(p[Tile.Index(x, y) + 3]) == 0) continue;
                int dx = k.X * Tile.Size + x, dy = k.Y * Tile.Size + y;
                if (dx < x0) x0 = dx; if (dy < y0) y0 = dy; if (dx > x1) x1 = dx; if (dy > y1) y1 = dy;
            }
        }
        return x1 < 0 ? null : (x0, y0, Math.Min(x1, Width - 1), Math.Min(y1, Height - 1));
    }

    /// <summary>Builds a selection from per-tile value arrays (Tile.Size² bytes each, 0..255).</summary>
    public static Selection FromValues(int width, int height, IEnumerable<KeyValuePair<TileKey, byte[]>> tiles)
    {
        var set = new TileSet();
        foreach (var (k, v) in tiles) set.Set(k, ToTile(v));
        return new Selection(set, width, height);
    }

    /// <summary>The selection's values for one tile (Tile.Size² bytes; zeros when nothing is selected there).</summary>
    public byte[] Values(TileKey k)
    {
        var v = new byte[Tile.Size * Tile.Size];
        var t = _tiles.Get(k);
        if (t == null) return v;
        var p = t.Values;
        for (int i = 0; i < v.Length; i++) v[i] = Px.To8(p[i * 4 + 3]);
        return v;
    }

    internal static TileData? ToTile(byte[] values)
    {
        bool any = false;
        foreach (var b in values) if (b != 0) { any = true; break; }
        if (!any) return null;
        var px = new ushort[Tile.Values];
        for (int i = 0; i < values.Length; i++) { ushort b = Px.From8(values[i]); px[i * 4] = b; px[i * 4 + 1] = b; px[i * 4 + 2] = b; px[i * 4 + 3] = b; }
        return TileData.Wrap(px);
    }

    /// <summary>
    /// The selection moved / scaled / rotated / distorted by <paramref name="transform"/> onto a canvas of the given
    /// size (with smooth edges where it is resampled). Null when nothing stays selected.
    /// </summary>
    public Selection? Transformed(Homography transform, int newW, int newH)
    {
        var moved = Resample.Transform(_tiles, Width, Height, transform, newW, newH);
        return FromAlpha(moved, newW, newH);
    }

    /// <summary>A selection from tiles whose alpha holds the value (after resampling the colour channels may not).</summary>
    internal static Selection? FromAlpha(IEnumerable<KeyValuePair<TileKey, TileData?>> tiles, int w, int h)
    {
        var list = new List<KeyValuePair<TileKey, byte[]>>();
        foreach (var (k, t) in tiles)
        {
            if (t == null) continue;
            var v = new byte[Tile.Size * Tile.Size];
            var p = t.Values;
            for (int i = 0; i < v.Length; i++) v[i] = Px.To8(p[i * 4 + 3]);
            list.Add(new(k, v));
        }
        var s = FromValues(w, h, list);
        return s.IsEmpty ? null : s;
    }

    internal TileSet TileSet => _tiles;

    /// <summary>Everything on the canvas.</summary>
    public static Selection All(int width, int height)
    {
        var set = new TileSet();
        int tx = Tile.CountFor(width), ty = Tile.CountFor(height);
        for (int y = 0; y < ty; y++)
        for (int x = 0; x < tx; x++)
        {
            var v = new byte[Tile.Size * Tile.Size];
            int w = Math.Min(Tile.Size, width - x * Tile.Size), h = Math.Min(Tile.Size, height - y * Tile.Size);
            for (int yy = 0; yy < h; yy++) v.AsSpan(yy * Tile.Size, w).Fill(255);
            set.Set(new TileKey(x, y), ToTile(v));
        }
        return new Selection(set, width, height);
    }

    /// <summary>Combines a new shape with the current selection (null = nothing selected yet).</summary>
    public static Selection? Combine(Selection? current, Selection shape, SelectionMode mode)
    {
        if (mode == SelectionMode.Replace || (current == null && mode == SelectionMode.Add)) return shape.IsEmpty ? null : shape;
        if (current == null) return mode == SelectionMode.Subtract || mode == SelectionMode.Intersect ? null : shape;
        var keys = current._tiles.Tiles.Select(t => t.Key).Union(shape._tiles.Tiles.Select(t => t.Key)).ToList();
        var result = new List<KeyValuePair<TileKey, byte[]>>();
        foreach (var k in keys)
        {
            var a = current.Values(k);
            var b = shape.Values(k);
            for (int i = 0; i < a.Length; i++)
                a[i] = mode switch
                {
                    SelectionMode.Add => Math.Max(a[i], b[i]),
                    SelectionMode.Subtract => (byte)((a[i] * (255 - b[i]) + 127) / 255),
                    _ => Math.Min(a[i], b[i]),
                };
            result.Add(new(k, a));
        }
        var s = FromValues(current.Width, current.Height, result);
        return s.IsEmpty ? null : s;
    }

    /// <summary>Everything that wasn't selected (and the reverse, for partial values).</summary>
    public static Selection? Invert(Selection? current, int width, int height)
    {
        if (current == null) return All(width, height);
        var result = new List<KeyValuePair<TileKey, byte[]>>();
        var all = All(width, height);
        foreach (var (k, _) in all.Tiles)
        {
            var a = all.Values(k);
            var c = current.Values(k);
            for (int i = 0; i < a.Length; i++) a[i] = (byte)(a[i] == 0 ? 0 : 255 - c[i]);
            result.Add(new(k, a));
        }
        var s = FromValues(width, height, result);
        return s.IsEmpty ? null : s;
    }
}
