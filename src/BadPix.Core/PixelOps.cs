namespace BadPix.Core;

/// <summary>An image cut out of the document (copy / cut): RGBA16 straight alpha, with where it came from.</summary>
public sealed record ClipImage(int X, int Y, int Width, int Height, ushort[] Rgba)
{
    /// <summary>From an 8-bit BGRA image (other programs' clipboard images).</summary>
    public static ClipImage FromBgra8(int x, int y, int w, int h, ReadOnlySpan<byte> bgra)
    {
        var v = new ushort[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            v[i] = Px.From8(bgra[i + 2]); v[i + 1] = Px.From8(bgra[i + 1]); v[i + 2] = Px.From8(bgra[i]); v[i + 3] = Px.From8(bgra[i + 3]);
        }
        return new ClipImage(x, y, w, h, v);
    }

    /// <summary>As 8-bit BGRA (for other programs).</summary>
    public byte[] ToBgra8() => ReferenceCompositor.ToBgra8(Rgba);
}

/// <summary>
/// Pixel edits that use the selection: delete, fill, copy/cut, paste. They work on what brushes paint on (the active
/// layer's pixels, or its mask while the mask is being edited) and return undoable steps. CPU, tested.
/// </summary>
public static class PixelOps
{
    /// <summary>The tile set brushes paint on right now, or null when that's a group's pixels (it has none).</summary>
    private static TileSet? Target(Document doc) =>
        doc.EditMask ? doc.ActiveLayer.Mask!.Tiles : doc.ActiveLayer.HasPixels ? doc.ActiveLayer.Tiles : null;

    /// <summary>
    /// Clears the selected pixels (made transparent; on a mask: hidden, i.e. black). Needs a selection: deleting
    /// "everything" by accident is too easy.
    /// </summary>
    public static HistoryStep? DeleteSelected(Document doc) =>
        doc.Selection == null ? null : Edit(doc, "Delete", (px, sel, mask, lockAlpha) =>
        {
            for (int i = 0; i < sel.Length; i++)
            {
                if (sel[i] == 0) continue;
                float k = 1 - sel[i] / 255f;
                if (mask) for (int c = 0; c < 3; c++) px[i * 4 + c] = Px.Q(Px.F(px[i * 4 + c]) * k);
                else if (!lockAlpha) px[i * 4 + 3] = Px.Q(Px.F(px[i * 4 + 3]) * k);
            }
        });

    /// <summary>Fills the selection (or everything, without one) with a colour; on a mask, with its grey.</summary>
    public static HistoryStep? Fill(Document doc, (byte R, byte G, byte B) color) =>
        Edit(doc, "Fill", (px, sel, mask, lockAlpha) =>
        {
            byte grey = (byte)Math.Round(0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
            var (cr, cg, cb) = mask ? (grey / 255f, grey / 255f, grey / 255f) : (color.R / 255f, color.G / 255f, color.B / 255f);
            for (int i = 0; i < sel.Length; i++)
            {
                if (sel[i] == 0) continue;
                int o = i * 4;
                var (r, g, b, a) = BrushMath.Merge(Px.F(px[o]), Px.F(px[o + 1]), Px.F(px[o + 2]), Px.F(px[o + 3]), sel[i] / 255f,
                    BrushMode.Paint, cr, cg, cb, !mask && lockAlpha);
                px[o] = Px.Q(r); px[o + 1] = Px.Q(g); px[o + 2] = Px.Q(b); px[o + 3] = Px.Q(a);
            }
        });

    private static HistoryStep? Edit(Document doc, string label, Action<ushort[], byte[], bool, bool> change)
    {
        var target = Target(doc);
        var layer = doc.ActiveLayer;
        if (target == null || layer.LockPixels) return null;
        bool mask = doc.EditMask;
        var changes = new List<TileChange>();
        var full = new byte[Tile.Size * Tile.Size];
        for (int ty = 0; ty < doc.TilesY; ty++)
        for (int tx = 0; tx < doc.TilesX; tx++)
        {
            var k = new TileKey(tx, ty);
            byte[] sel;
            if (doc.Selection is { } s) { if (s.Get(k) == null) continue; sel = s.Values(k); }
            else sel = CanvasPart(doc, k, full);
            var old = target.Get(k);
            var px = new ushort[Tile.Values];
            if (old != null) old.Values.CopyTo(px);
            else if (target.WhiteByDefault) px.AsSpan().Fill(Px.Max);
            change(px, sel, mask, layer.LockAlpha);
            target.Set(k, TileData.Wrap(px));
            var now = target.Get(k);
            if (now != old) changes.Add(new TileChange(layer, k, old, now, mask));
        }
        return changes.Count == 0 ? null : new HistoryStep(label, changes);
    }

    /// <summary>255 for the part of a tile inside the canvas, 0 outside (edge tiles stick out).</summary>
    private static byte[] CanvasPart(Document doc, TileKey k, byte[] buffer)
    {
        Array.Clear(buffer);
        int w = Math.Min(Tile.Size, doc.Width - k.X * Tile.Size), h = Math.Min(Tile.Size, doc.Height - k.Y * Tile.Size);
        for (int y = 0; y < h; y++) buffer.AsSpan(y * Tile.Size, w).Fill(255);
        return buffer;
    }

    /// <summary>
    /// Copies the selected part (or everything) of a layer, or of the visible image when <paramref name="merged"/> is given
    /// (RGBA16 of the whole canvas). Partly selected pixels come out partly transparent. Null when nothing is there.
    /// </summary>
    public static ClipImage? Copy(Document doc, ushort[]? merged = null)
    {
        var bounds = doc.Selection?.Bounds() ?? (0, 0, doc.Width - 1, doc.Height - 1);
        var (x0, y0, x1, y1) = bounds;
        int w = x1 - x0 + 1, h = y1 - y0 + 1;
        var layer = doc.ActiveLayer;
        if (merged == null && !layer.HasPixels) return null;
        var dst = new ushort[w * h * 4];
        bool any = false;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int dx = x0 + x, dy = y0 + y;
            byte s = doc.Selection?.ValueAt(dx, dy) ?? 255;
            if (s == 0) continue;
            (ushort R, ushort G, ushort B, ushort A) p;
            if (merged != null) { int i = (dy * doc.Width + dx) * 4; p = (merged[i], merged[i + 1], merged[i + 2], merged[i + 3]); }
            else p = Document.Pixel16(layer, dx, dy);
            int o = (y * w + x) * 4;
            dst[o] = p.R; dst[o + 1] = p.G; dst[o + 2] = p.B; dst[o + 3] = (ushort)((p.A * (uint)s + 127) / 255);
            any |= dst[o + 3] != 0;
        }
        return any ? new ClipImage(x0, y0, w, h, dst) : null;
    }

    /// <summary>
    /// A new layer holding an image placed at (x, y), above the active layer. Used by paste (in place for BadPIX copies;
    /// centred for images from other programs). What doesn't fit on the canvas is kept beyond its edge (within
    /// <see cref="Document.Reach"/>), so a screenshot of two monitors arrives whole, ready to be moved or scaled down.
    /// </summary>
    public static HistoryStep PasteAsLayer(Document doc, ClipImage img, string name = "Pasted")
    {
        var layer = new Layer(name);
        var reach = doc.Reach;
        int x0 = Math.Max(img.X, reach.X0), y0 = Math.Max(img.Y, reach.Y0);
        int x1 = Math.Min(img.X + img.Width, reach.X1), y1 = Math.Min(img.Y + img.Height, reach.Y1);   // exclusive
        if (x1 > x0 && y1 > y0)
            for (int ty = Tile.Of(y0); ty <= Tile.Of(y1 - 1); ty++)
            for (int tx = Tile.Of(x0); tx <= Tile.Of(x1 - 1); tx++)
            {
                int ox = tx * Tile.Size, oy = ty * Tile.Size;
                int cx0 = Math.Max(x0, ox), cx1 = Math.Min(x1, ox + Tile.Size), cy0 = Math.Max(y0, oy), cy1 = Math.Min(y1, oy + Tile.Size);
                var px = new ushort[Tile.Values];
                for (int y = cy0; y < cy1; y++)
                    img.Rgba.AsSpan(((y - img.Y) * img.Width + (cx0 - img.X)) * 4, (cx1 - cx0) * 4)
                        .CopyTo(px.AsSpan(Tile.Index(cx0 - ox, y - oy)));
                layer.Tiles.Set(new TileKey(tx, ty), TileData.Wrap(px));
            }
        return LayerOps.Insert(doc, layer, "Paste");
    }
}
