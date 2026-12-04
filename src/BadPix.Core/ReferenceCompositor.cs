namespace BadPix.Core;

/// <summary>
/// CPU reference of the layer compositor: plain and slow on purpose. The app composites on the GPU; tests check the GPU
/// against this, and it serves the cheap one-pixel jobs (the eyedropper) and merging layers.
/// </summary>
public static class ReferenceCompositor
{
    public static (byte B, byte G, byte R, byte A) Pixel(Document doc, int x, int y)
    {
        var acc = (R: 0f, G: 0f, B: 0f, A: 0f);
        foreach (var l in doc.Layers)
        {
            if (!l.Visible) continue;
            var (b, g, r, a) = Document.PixelOf(l, x, y);
            if (a == 0) continue;
            acc = BlendMath.Over(acc, (r / 255f, g / 255f, b / 255f, a / 255f), l.Blend, l.Opacity);
        }
        return (BrushMath.ToByte(acc.B), BrushMath.ToByte(acc.G), BrushMath.ToByte(acc.R), BrushMath.ToByte(acc.A));
    }

    public static byte[] Composite(Document doc)
    {
        var dst = new byte[doc.CheckedBufferSize()];
        for (int y = 0; y < doc.Height; y++)
        for (int x = 0; x < doc.Width; x++)
        {
            var (b, g, r, a) = Pixel(doc, x, y);
            int i = (y * doc.Width + x) * 4;
            dst[i] = b; dst[i + 1] = g; dst[i + 2] = r; dst[i + 3] = a;
        }
        return dst;
    }

    /// <summary>
    /// The pixels of <paramref name="upper"/> composited onto <paramref name="lower"/> (merge down). The lower layer's own
    /// opacity and blend mode are not applied: they stay on the merged layer.
    /// </summary>
    public static Dictionary<TileKey, TileData?> MergeTiles(Layer lower, Layer upper)
    {
        var result = new Dictionary<TileKey, TileData?>();
        foreach (var (key, up) in upper.Tiles.Tiles)
        {
            var low = lower.Tiles.Get(key);
            var px = new byte[Tile.ByteCount];
            low?.Pixels.CopyTo(px);
            var u = up.Pixels;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (u[i + 3] == 0) continue;
                var o = BlendMath.Over((px[i + 2] / 255f, px[i + 1] / 255f, px[i] / 255f, px[i + 3] / 255f),
                    (u[i + 2] / 255f, u[i + 1] / 255f, u[i] / 255f, u[i + 3] / 255f), upper.Blend, upper.Opacity);
                px[i] = BrushMath.ToByte(o.B); px[i + 1] = BrushMath.ToByte(o.G); px[i + 2] = BrushMath.ToByte(o.R); px[i + 3] = BrushMath.ToByte(o.A);
            }
            result[key] = TileData.Wrap(px);
        }
        return result;
    }
}
