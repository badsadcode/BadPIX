namespace BadPix.Core;

using Rgba = (float R, float G, float B, float A);

/// <summary>
/// CPU reference of the layer compositor: plain and slow on purpose. The app composites on the GPU (Shaders/Canvas.hlsl,
/// CSComposite); tests check the GPU against this. It also serves the cheap one-pixel jobs (the eyedropper) and merges.
///
/// The rules, at every level of the tree, bottom to top, skipping hidden things:
/// * raster layer: its pixel (alpha × mask) blended over the backdrop with its blend mode and opacity;
/// * group: its children composited onto a transparent backdrop (isolated), then that result blended over the backdrop
///   with the group's blend mode, opacity and mask;
/// * pass-through group: its children composited straight onto the backdrop, then faded back towards the original
///   backdrop by (1 − opacity × mask);
/// * adjustment layer: the backdrop so far, recoloured (<see cref="AdjustmentMath.Composite"/>), with its blend mode
///   and opacity × mask. Inside an isolated group it only reaches what's in the group.
/// </summary>
public static class ReferenceCompositor
{
    public static (byte B, byte G, byte R, byte A) Pixel(Document doc, int x, int y)
    {
        var acc = List(doc.Layers, (0, 0, 0, 0), x, y);
        return (BrushMath.ToByte(acc.B), BrushMath.ToByte(acc.G), BrushMath.ToByte(acc.R), BrushMath.ToByte(acc.A));
    }

    private static Rgba List(IReadOnlyList<Layer> layers, Rgba acc, int x, int y)
    {
        foreach (var l in layers)
        {
            if (!l.Visible) continue;
            float m = l.HasActiveMask ? l.Mask!.ValueAt(x, y) / 255f : 1f;
            if (l.Adjustment is { } adj)
            {
                acc = AdjustmentMath.Composite(acc, adj, l.Blend, l.Opacity * m);
            }
            else if (l.IsGroup)
            {
                if (l.Blend == BlendMode.PassThrough) acc = BlendMath.LerpPremul(acc, List(l.Children, acc, x, y), l.Opacity * m);
                else acc = BlendMath.Over(acc, List(l.Children, (0, 0, 0, 0), x, y), l.Blend, l.Opacity * m);
            }
            else
            {
                var (b, g, r, a) = Document.PixelOf(l, x, y);
                if (a == 0) continue;
                acc = BlendMath.Over(acc, (r / 255f, g / 255f, b / 255f, a / 255f), l.Blend, l.Opacity * m);
            }
        }
        return acc;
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
    /// The pixels of <paramref name="upper"/> (alpha × its mask, if enabled) composited onto <paramref name="lower"/>
    /// (merge down). The lower layer's own opacity, blend mode and mask are not applied: they stay on the merged layer.
    /// </summary>
    public static Dictionary<TileKey, TileData?> MergeTiles(Layer lower, Layer upper)
    {
        if (upper.Adjustment is { } adj) return AdjustTiles(lower, adj, upper.Blend, upper.Opacity, upper.HasActiveMask ? upper.Mask : null);
        var result = new Dictionary<TileKey, TileData?>();
        foreach (var (key, up) in upper.Tiles.Tiles)
        {
            var low = lower.Tiles.Get(key);
            var mask = upper.HasActiveMask ? upper.Mask!.Tiles.Get(key) : null;
            var px = new byte[Tile.ByteCount];
            low?.Pixels.CopyTo(px);
            var u = up.Pixels;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (u[i + 3] == 0) continue;
                float m = mask != null ? mask.Pixels[i + 2] / 255f : 1f;
                var o = BlendMath.Over((px[i + 2] / 255f, px[i + 1] / 255f, px[i] / 255f, px[i + 3] / 255f),
                    (u[i + 2] / 255f, u[i + 1] / 255f, u[i] / 255f, u[i + 3] / 255f), upper.Blend, upper.Opacity * m);
                px[i] = BrushMath.ToByte(o.B); px[i + 1] = BrushMath.ToByte(o.G); px[i + 2] = BrushMath.ToByte(o.R); px[i + 3] = BrushMath.ToByte(o.A);
            }
            result[key] = TileData.Wrap(px);
        }
        return result;
    }

    /// <summary>
    /// An adjustment burnt into a layer's pixels (merging an adjustment layer down): what it would show, so only where
    /// the layer has pixels, faded by opacity × mask.
    /// </summary>
    public static Dictionary<TileKey, TileData?> AdjustTiles(Layer layer, Adjustment adj, BlendMode blend, float opacity, LayerMask? mask)
    {
        var result = new Dictionary<TileKey, TileData?>();
        foreach (var (key, tile) in layer.Tiles.Tiles)
        {
            var m = mask?.Tiles.Get(key);
            var px = tile.Pixels.ToArray();
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] == 0) continue;
                float t = opacity * (m != null ? m.Pixels[i + 2] / 255f : 1f);
                var o = AdjustmentMath.Composite((px[i + 2] / 255f, px[i + 1] / 255f, px[i] / 255f, px[i + 3] / 255f), adj, blend, t);
                px[i] = BrushMath.ToByte(o.B); px[i + 1] = BrushMath.ToByte(o.G); px[i + 2] = BrushMath.ToByte(o.R);
            }
            result[key] = TileData.Wrap(px);
        }
        return result;
    }

    /// <summary>A raster layer's tiles with its mask burnt into the alpha ("apply mask").</summary>
    public static Dictionary<TileKey, TileData?> ApplyMask(Layer layer)
    {
        var result = new Dictionary<TileKey, TileData?>();
        if (layer.Mask == null) return result;
        foreach (var (key, mask) in layer.Mask.Tiles.Tiles)
        {
            if (layer.Tiles.Get(key) is not { } tile) continue; // nothing to hide there
            var px = tile.Pixels.ToArray();
            var m = mask.Pixels;
            for (int i = 0; i < px.Length; i += 4) px[i + 3] = (byte)((px[i + 3] * m[i + 2] + 127) / 255);
            result[key] = TileData.Wrap(px);
        }
        return result;
    }
}
