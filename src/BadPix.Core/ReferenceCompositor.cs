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
    /// <summary>The composited colour at a canvas pixel, 0..1 straight alpha.</summary>
    public static Rgba Pixel(Document doc, int x, int y) => List(doc.Layers, (0, 0, 0, 0), x, y);

    private static Rgba List(IReadOnlyList<Layer> layers, Rgba acc, int x, int y)
    {
        foreach (var l in layers)
        {
            if (!l.Visible) continue;
            float m = l.HasActiveMask ? l.Mask!.Value(x, y) : 1f;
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
                var c = Document.PixelF(l, x, y);
                if (c.A <= 0) continue;
                acc = BlendMath.Over(acc, c, l.Blend, l.Opacity * m);
            }
        }
        return acc;
    }

    /// <summary>The whole canvas as 16-bit RGBA.</summary>
    public static ushort[] Composite16(Document doc)
    {
        var dst = new ushort[doc.CheckedBufferSize()];
        for (int y = 0; y < doc.Height; y++)
        for (int x = 0; x < doc.Width; x++)
        {
            var c = Pixel(doc, x, y);
            int i = (y * doc.Width + x) * 4;
            dst[i] = Px.Q(c.R); dst[i + 1] = Px.Q(c.G); dst[i + 2] = Px.Q(c.B); dst[i + 3] = Px.Q(c.A);
        }
        return dst;
    }

    /// <summary>The whole canvas as 8-bit BGRA (tests and anything that wants 8 bits).</summary>
    public static byte[] Composite(Document doc) => ToBgra8(Composite16(doc));

    /// <summary>16-bit RGBA → 8-bit BGRA.</summary>
    public static byte[] ToBgra8(ReadOnlySpan<ushort> rgba)
    {
        var o = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            o[i] = Px.To8(rgba[i + 2]); o[i + 1] = Px.To8(rgba[i + 1]); o[i + 2] = Px.To8(rgba[i]); o[i + 3] = Px.To8(rgba[i + 3]);
        }
        return o;
    }

    private static Rgba At(ReadOnlySpan<ushort> v, int i) => (Px.F(v[i]), Px.F(v[i + 1]), Px.F(v[i + 2]), Px.F(v[i + 3]));

    private static void Put(Span<ushort> v, int i, Rgba c)
    {
        v[i] = Px.Q(c.R); v[i + 1] = Px.Q(c.G); v[i + 2] = Px.Q(c.B); v[i + 3] = Px.Q(c.A);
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
            var px = new ushort[Tile.Values];
            low?.Values.CopyTo(px);
            var u = up.Values;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (u[i + 3] == 0) continue;
                float m = mask != null ? Px.F(mask.Values[i]) : 1f;
                Put(px, i, BlendMath.Over(At(px, i), At(u, i), upper.Blend, upper.Opacity * m));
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
            var px = tile.Values.ToArray();
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] == 0) continue;
                float t = opacity * (m != null ? Px.F(m.Values[i]) : 1f);
                var o = AdjustmentMath.Composite(At(px, i), adj, blend, t);
                px[i] = Px.Q(o.R); px[i + 1] = Px.Q(o.G); px[i + 2] = Px.Q(o.B);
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
            var px = tile.Values.ToArray();
            var m = mask.Values;
            for (int i = 0; i < px.Length; i += 4) px[i + 3] = (ushort)((px[i + 3] * (uint)m[i] + 32767) / 65535);
            result[key] = TileData.Wrap(px);
        }
        return result;
    }
}
