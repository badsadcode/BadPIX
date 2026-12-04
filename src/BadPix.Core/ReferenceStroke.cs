namespace BadPix.Core;

/// <summary>
/// The CPU reference implementation of a brush stroke: plain, slow, obviously correct C#. The app paints on the GPU;
/// tests check that the GPU result matches this one (docs/ARCHITECTURE.md §12).
/// </summary>
public sealed class ReferenceStroke(Document doc, Layer layer, BrushSettings brush)
{
    private readonly Dictionary<TileKey, float[]> _mask = [];

    public IReadOnlyCollection<TileKey> TouchedTiles => _mask.Keys;

    public void Apply(Dab d)
    {
        // Pixel (x, y) covers [x, x+1); its centre is at x + 0.5.
        int x0 = Math.Max(0, (int)MathF.Floor(d.X - d.Radius - 1)), x1 = Math.Min(doc.Width - 1, (int)MathF.Ceiling(d.X + d.Radius + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(d.Y - d.Radius - 1)), y1 = Math.Min(doc.Height - 1, (int)MathF.Ceiling(d.Y + d.Radius + 1));
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            float dx = x + 0.5f - d.X, dy = y + 0.5f - d.Y;
            float cov = BrushMath.Coverage(MathF.Sqrt(dx * dx + dy * dy), d.Radius, d.Hardness);
            if (cov <= 0) continue;
            var key = new TileKey(x / Tile.Size, y / Tile.Size);
            if (!_mask.TryGetValue(key, out var m)) _mask[key] = m = new float[Tile.Size * Tile.Size];
            int i = (y % Tile.Size) * Tile.Size + x % Tile.Size;
            m[i] = BrushMath.Accumulate(m[i], cov, d.Flow);
        }
    }

    public ReferenceStroke(Document doc, BrushSettings brush) : this(doc, doc.ActiveLayer, brush) { }

    /// <summary>Merges the stroke into the layer and returns the undo step.</summary>
    public HistoryStep Commit(string label)
    {
        var changes = new List<TileChange>();
        var (cr, cg, cb) = (brush.Color.R / 255f, brush.Color.G / 255f, brush.Color.B / 255f);
        foreach (var (key, mask) in _mask)
        {
            var old = layer.Tiles.Get(key);
            var px = new byte[Tile.ByteCount];
            old?.Pixels.CopyTo(px);
            for (int i = 0; i < mask.Length; i++)
            {
                float sa = mask[i] * brush.Opacity;
                if (sa <= 0) continue;
                int o = i * 4;
                var (r, g, b, a) = BrushMath.Merge(px[o + 2] / 255f, px[o + 1] / 255f, px[o] / 255f, px[o + 3] / 255f, sa, brush.Mode, cr, cg, cb, layer.LockAlpha);
                px[o] = BrushMath.ToByte(b); px[o + 1] = BrushMath.ToByte(g); px[o + 2] = BrushMath.ToByte(r); px[o + 3] = BrushMath.ToByte(a);
            }
            layer.Tiles.Set(key, TileData.Wrap(px));
            changes.Add(new TileChange(layer, key, old, layer.Tiles.Get(key)));
        }
        return new HistoryStep(label, changes);
    }
}
