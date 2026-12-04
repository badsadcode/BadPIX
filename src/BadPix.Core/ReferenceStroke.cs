namespace BadPix.Core;

/// <summary>
/// The CPU reference implementation of a brush stroke: plain, slow, obviously correct C#. The app paints on the GPU;
/// tests check that the GPU result matches this one (docs/ARCHITECTURE.md §12).
/// </summary>
/// <param name="mask">Paint into the layer's mask instead of its pixels (the brush colour should then be grey).</param>
public sealed class ReferenceStroke(Document doc, Layer layer, BrushSettings brush, bool mask = false)
{
    private readonly Dictionary<TileKey, float[]> _mask = [];
    private readonly BrushTip? _tip = BrushTip.Get(brush.Tip);
    private readonly Grain? _grain = Grain.Get(brush.Grain);

    public IReadOnlyCollection<TileKey> TouchedTiles => _mask.Keys;

    public void Apply(Dab d)
    {
        // Pixel (x, y) covers [x, x+1); its centre is at x + 0.5.
        int x0 = Math.Max(0, (int)MathF.Floor(d.X - d.Radius - 1)), x1 = Math.Min(doc.Width - 1, (int)MathF.Ceiling(d.X + d.Radius + 1));
        int y0 = Math.Max(0, (int)MathF.Floor(d.Y - d.Radius - 1)), y1 = Math.Min(doc.Height - 1, (int)MathF.Ceiling(d.Y + d.Radius + 1));
        float lod = _tip?.LodFor(d.Radius) ?? 0;
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            float cov = BrushMath.DabCoverage(d, _tip, lod, x + 0.5f, y + 0.5f);
            if (cov <= 0) continue;
            var key = new TileKey(x / Tile.Size, y / Tile.Size);
            if (!_mask.TryGetValue(key, out var m)) _mask[key] = m = new float[Tile.Size * Tile.Size];
            int i = (y % Tile.Size) * Tile.Size + x % Tile.Size;
            m[i] = BrushMath.Accumulate(m[i], cov, d.Flow);
        }
    }

    public ReferenceStroke(Document doc, BrushSettings brush) : this(doc, doc.ActiveLayer, brush, doc.EditMask) { }

    /// <summary>Merges the stroke into the layer and returns the undo step.</summary>
    public HistoryStep Commit(string label)
    {
        var changes = new List<TileChange>();
        var (cr, cg, cb) = (brush.Color.R / 255f, brush.Color.G / 255f, brush.Color.B / 255f);
        var target = mask ? layer.Mask!.Tiles : layer.Tiles;
        var selection = doc.Selection;
        bool lockAlpha = !mask && layer.LockAlpha;
        foreach (var (key, strokeMask) in _mask)
        {
            var sel = selection?.Values(key);
            var old = target.Get(key);
            var px = new ushort[Tile.Values];
            if (old != null) old.Values.CopyTo(px);
            else if (target.WhiteByDefault) px.AsSpan().Fill(Px.Max);
            for (int i = 0; i < strokeMask.Length; i++)
            {
                float sa = strokeMask[i] * brush.Opacity * (sel != null ? sel[i] / 255f : 1f); // painting stays inside the selection
                sa *= Grain.Factor(_grain, key.X * Tile.Size + i % Tile.Size + 0.5f, key.Y * Tile.Size + i / Tile.Size + 0.5f, brush.GrainScale, brush.GrainStrength);
                if (sa <= 0) continue;
                int o = i * 4;
                var (r, g, b, a) = BrushMath.Merge(Px.F(px[o]), Px.F(px[o + 1]), Px.F(px[o + 2]), Px.F(px[o + 3]), sa, brush.Mode, cr, cg, cb, lockAlpha);
                px[o] = Px.Q(r); px[o + 1] = Px.Q(g); px[o + 2] = Px.Q(b); px[o + 3] = Px.Q(a);
            }
            target.Set(key, TileData.Wrap(px));
            changes.Add(new TileChange(layer, key, old, target.Get(key), mask));
        }
        return new HistoryStep(label, changes);
    }
}
