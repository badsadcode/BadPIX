namespace BadPix.Core;

/// <summary>
/// A 2D projective transform (3×3 matrix, column vectors): covers moving, scaling, rotating, skewing and perspective.
/// Points are document coordinates where pixel (x, y) covers [x, x+1) × [y, y+1).
/// </summary>
public readonly record struct Homography(double A, double B, double C, double D, double E, double F, double G, double H, double I)
{
    public static readonly Homography Identity = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Homography Translation(double dx, double dy) => new(1, 0, dx, 0, 1, dy, 0, 0, 1);

    /// <summary>Scale (sx, sy) and rotation (radians) around a pivot, then a move by (dx, dy).</summary>
    public static Homography Similar(double sx, double sy, double angle, double px, double py, double dx = 0, double dy = 0)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        // p' = R·S·(p − pivot) + pivot + d
        double a = c * sx, b = -s * sy, d = s * sx, e = c * sy;
        return new(a, b, px + dx - a * px - b * py, d, e, py + dy - d * px - e * py, 0, 0, 1);
    }

    public (double X, double Y) Apply(double x, double y)
    {
        double w = G * x + H * y + I;
        return ((A * x + B * y + C) / w, (D * x + E * y + F) / w);
    }

    public static Homography operator *(Homography m, Homography n) => new(
        m.A * n.A + m.B * n.D + m.C * n.G, m.A * n.B + m.B * n.E + m.C * n.H, m.A * n.C + m.B * n.F + m.C * n.I,
        m.D * n.A + m.E * n.D + m.F * n.G, m.D * n.B + m.E * n.E + m.F * n.H, m.D * n.C + m.E * n.F + m.F * n.I,
        m.G * n.A + m.H * n.D + m.I * n.G, m.G * n.B + m.H * n.E + m.I * n.H, m.G * n.C + m.H * n.F + m.I * n.I);

    public Homography Inverse()
    {
        double det = A * (E * I - F * H) - B * (D * I - F * G) + C * (D * H - E * G);
        if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("This transform squashes the image flat.");
        return new(
            (E * I - F * H) / det, (C * H - B * I) / det, (B * F - C * E) / det,
            (F * G - D * I) / det, (A * I - C * G) / det, (C * D - A * F) / det,
            (D * H - E * G) / det, (B * G - A * H) / det, (A * E - B * D) / det);
    }

    /// <summary>The transform taking the unit square's corners (0,0),(1,0),(1,1),(0,1) to <paramref name="q"/>.</summary>
    public static Homography SquareToQuad((double X, double Y)[] q)
    {
        var (x0, y0) = q[0]; var (x1, y1) = q[1]; var (x2, y2) = q[2]; var (x3, y3) = q[3];
        double sx = x0 - x1 + x2 - x3, sy = y0 - y1 + y2 - y3;
        if (Math.Abs(sx) < 1e-12 && Math.Abs(sy) < 1e-12)
            return new(x1 - x0, x3 - x0, x0, y1 - y0, y3 - y0, y0, 0, 0, 1); // parallelogram: no perspective
        double dx1 = x1 - x2, dx2 = x3 - x2, dy1 = y1 - y2, dy2 = y3 - y2;
        double den = dx1 * dy2 - dx2 * dy1;
        double g = (sx * dy2 - dx2 * sy) / den, h = (dx1 * sy - sx * dy1) / den;
        return new(x1 - x0 + g * x1, x3 - x0 + h * x3, x0, y1 - y0 + g * y1, y3 - y0 + h * y3, y0, g, h, 1);
    }

    /// <summary>The transform taking rectangle <paramref name="r"/>'s corners (clockwise from top-left) to quad <paramref name="q"/>.</summary>
    public static Homography RectToQuad((double X0, double Y0, double X1, double Y1) r, (double X, double Y)[] q)
    {
        var rectToSquare = new Homography(1 / (r.X1 - r.X0), 0, -r.X0 / (r.X1 - r.X0), 0, 1 / (r.Y1 - r.Y0), -r.Y0 / (r.Y1 - r.Y0), 0, 0, 1);
        return SquareToQuad(q) * rectToSquare;
    }

    public bool IsIntegerTranslation =>
        A == 1 && B == 0 && D == 0 && E == 1 && G == 0 && H == 0 && I == 1 && C == Math.Round(C) && F == Math.Round(F);
}

/// <summary>
/// Pixel resampling for transforms and resizing: the CPU reference (Shaders/Canvas.hlsl samples the same way for the
/// live preview). Bilinear on premultiplied values, so transparent edges don't darken.
/// </summary>
public static class Resample
{
    /// <summary>A straight-alpha BGRA pixel of a tile set (outside stored tiles or outside <paramref name="b"/>: the default).</summary>
    private static (float B, float G, float R, float A) Texel(TileSet tiles, int x, int y, PixelRect b)
    {
        if (!b.Contains(x, y)) return tiles.WhiteByDefault ? (1, 1, 1, 1) : (0, 0, 0, 0);
        int tx = Tile.Of(x), ty = Tile.Of(y);
        var t = tiles.Get(new TileKey(tx, ty));
        if (t == null) return tiles.WhiteByDefault ? (1, 1, 1, 1) : (0, 0, 0, 0);
        int i = (y - ty * Tile.Size) * Tile.Stride + (x - tx * Tile.Size) * 4;
        var p = t.Pixels;
        return (p[i] / 255f, p[i + 1] / 255f, p[i + 2] / 255f, p[i + 3] / 255f);
    }

    /// <summary>Bilinear sample at document point (sx, sy) (pixel centres at +0.5), premultiplied, returned straight.</summary>
    public static (float B, float G, float R, float A) Bilinear(TileSet tiles, double sx, double sy, int w, int h) =>
        Bilinear(tiles, sx, sy, PixelRect.Canvas(w, h));

    /// <summary>Bilinear sample; pixels outside <paramref name="b"/> count as the default.</summary>
    public static (float B, float G, float R, float A) Bilinear(TileSet tiles, double sx, double sy, PixelRect b)
    {
        double fx = sx - 0.5, fy = sy - 0.5;
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        float tx = (float)(fx - x0), ty = (float)(fy - y0);
        float pb = 0, pg = 0, pr = 0, pa = 0;
        void Acc((float B, float G, float R, float A) c, float wgt)
        {
            pb += c.B * c.A * wgt; pg += c.G * c.A * wgt; pr += c.R * c.A * wgt; pa += c.A * wgt;
        }
        Acc(Texel(tiles, x0, y0, b), (1 - tx) * (1 - ty));
        Acc(Texel(tiles, x0 + 1, y0, b), tx * (1 - ty));
        Acc(Texel(tiles, x0, y0 + 1, b), (1 - tx) * ty);
        Acc(Texel(tiles, x0 + 1, y0 + 1, b), tx * ty);
        return pa <= 0 ? (0, 0, 0, 0) : (pb / pa, pg / pa, pr / pa, pa);
    }

    /// <summary>
    /// The pixels of <paramref name="src"/> (a <paramref name="w"/>×<paramref name="h"/> canvas) seen through
    /// <paramref name="transform"/> (source → destination), on a <paramref name="newW"/>×<paramref name="newH"/> canvas.
    /// Only the region the transformed source covers is computed; everything else is the default.
    /// </summary>
    public static Dictionary<TileKey, TileData?> Transform(TileSet src, int w, int h, Homography transform, int newW, int newH) =>
        Transform(src, PixelRect.Canvas(w, h), transform, PixelRect.Canvas(newW, newH));

    /// <summary>
    /// The pixels of <paramref name="src"/> inside <paramref name="from"/>, through <paramref name="transform"/>,
    /// kept inside <paramref name="to"/>. With a document's <see cref="Document.Reach"/> for both, pixels moved off the
    /// canvas are kept (layer moves and transforms); with the canvas for both, they are cut off (canvas operations).
    /// </summary>
    public static Dictionary<TileKey, TileData?> Transform(TileSet src, PixelRect from, Homography transform, PixelRect to)
    {
        var result = new Dictionary<TileKey, TileData?>();
        // Only stored tiles can change anything: elsewhere the default maps to the default (transparent, or white masks).
        if (src.Count == 0) return result;
        // Bounding box of the source content, through the transform, clipped to the destination.
        var (sx0, sy0, sx1, sy1) = ContentBounds(src, from);
        var corners = new[] { transform.Apply(sx0, sy0), transform.Apply(sx1, sy0), transform.Apply(sx1, sy1), transform.Apply(sx0, sy1) };
        int dx0 = (int)Math.Max(to.X0, Math.Floor(corners.Min(c => c.X)) - 1), dy0 = (int)Math.Max(to.Y0, Math.Floor(corners.Min(c => c.Y)) - 1);
        int dx1 = (int)Math.Min(to.X1 - 1, Math.Ceiling(corners.Max(c => c.X)) + 1), dy1 = (int)Math.Min(to.Y1 - 1, Math.Ceiling(corners.Max(c => c.Y)) + 1);
        if (dx1 < dx0 || dy1 < dy0) return result;
        var inv = transform.Inverse();
        bool exact = transform.IsIntegerTranslation;
        for (int ty = Tile.Of(dy0); ty <= Tile.Of(dy1); ty++)
        for (int tx = Tile.Of(dx0); tx <= Tile.Of(dx1); tx++)
        {
            var px = new byte[Tile.ByteCount];
            if (src.WhiteByDefault) px.AsSpan().Fill(255);
            for (int y = 0; y < Tile.Size; y++)
            {
                int dy = ty * Tile.Size + y;
                if (dy < dy0 || dy > dy1) continue;
                for (int x = 0; x < Tile.Size; x++)
                {
                    int dx = tx * Tile.Size + x;
                    if (dx < dx0 || dx > dx1) continue;
                    var (sx, sy) = inv.Apply(dx + 0.5, dy + 0.5);
                    var c = exact ? Texel(src, (int)Math.Floor(sx), (int)Math.Floor(sy), from) : Bilinear(src, sx, sy, from);
                    int o = y * Tile.Stride + x * 4;
                    px[o] = BrushMath.ToByte(c.B); px[o + 1] = BrushMath.ToByte(c.G); px[o + 2] = BrushMath.ToByte(c.R); px[o + 3] = BrushMath.ToByte(c.A);
                }
            }
            result[new TileKey(tx, ty)] = TileData.Wrap(px);
        }
        return result;
    }

    /// <summary>Bounding rectangle (document units) of the stored tiles inside <paramref name="b"/> (all of it when none are stored).</summary>
    public static (double X0, double Y0, double X1, double Y1) ContentBounds(TileSet tiles, PixelRect b)
    {
        if (tiles.Count == 0) return (b.X0, b.Y0, b.X1, b.Y1);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        foreach (var (k, _) in tiles.Tiles)
        {
            minX = Math.Min(minX, k.X); minY = Math.Min(minY, k.Y); maxX = Math.Max(maxX, k.X); maxY = Math.Max(maxY, k.Y);
        }
        return (Math.Max(b.X0, minX * Tile.Size), Math.Max(b.Y0, minY * Tile.Size), Math.Min(b.X1, (maxX + 1) * Tile.Size), Math.Min(b.Y1, (maxY + 1) * Tile.Size));
    }

    /// <summary>Tight bounding box of non-transparent pixels on the canvas (inclusive), or null when empty.</summary>
    public static (int X0, int Y0, int X1, int Y1)? OpaqueBounds(TileSet tiles, int w, int h) => OpaqueBounds(tiles, PixelRect.Canvas(w, h));

    /// <summary>Tight bounding box of non-transparent pixels inside <paramref name="b"/> (inclusive), or null when empty.</summary>
    public static (int X0, int Y0, int X1, int Y1)? OpaqueBounds(TileSet tiles, PixelRect b)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var (k, t) in tiles.Tiles)
        {
            var p = t.Pixels;
            for (int y = 0; y < Tile.Size; y++)
            for (int x = 0; x < Tile.Size; x++)
            {
                if (p[y * Tile.Stride + x * 4 + 3] == 0) continue;
                int dx = k.X * Tile.Size + x, dy = k.Y * Tile.Size + y;
                if (!b.Contains(dx, dy)) continue;
                if (dx < x0) x0 = dx; if (dy < y0) y0 = dy; if (dx > x1) x1 = dx; if (dy > y1) y1 = dy;
            }
        }
        return x1 == int.MinValue ? null : (x0, y0, x1, y1);
    }

    // ------------------------------------------------------------------ whole-buffer helpers (canvas operations)

    /// <summary>A tile set as one BGRA buffer (w×h), the default filling empty areas.</summary>
    public static byte[] ToBuffer(TileSet tiles, int w, int h)
    {
        var dst = new byte[checked(w * h * 4)];
        if (tiles.WhiteByDefault) dst.AsSpan().Fill(255);
        foreach (var (k, t) in tiles.Tiles)
        {
            if (k.X < 0 || k.Y < 0) continue;  // beyond the canvas (kept by layer moves): not part of the picture
            int x0 = k.X * Tile.Size, y0 = k.Y * Tile.Size;
            int cw = Math.Min(Tile.Size, w - x0), ch = Math.Min(Tile.Size, h - y0);
            if (cw <= 0 || ch <= 0) continue;
            for (int y = 0; y < ch; y++) t.Pixels.Slice(y * Tile.Stride, cw * 4).CopyTo(dst.AsSpan(((y0 + y) * w + x0) * 4, cw * 4));
        }
        return dst;
    }

    /// <summary>Replaces a tile set's contents with a w×h BGRA buffer (tiles equal to the default are dropped).</summary>
    public static Dictionary<TileKey, TileData?> FromBuffer(byte[] buf, int w, int h, bool whiteDefault)
    {
        var result = new Dictionary<TileKey, TileData?>();
        for (int ty = 0; ty < Tile.CountFor(h); ty++)
        for (int tx = 0; tx < Tile.CountFor(w); tx++)
        {
            int x0 = tx * Tile.Size, y0 = ty * Tile.Size;
            int cw = Math.Min(Tile.Size, w - x0), ch = Math.Min(Tile.Size, h - y0);
            var px = new byte[Tile.ByteCount];
            if (whiteDefault) px.AsSpan().Fill(255);
            for (int y = 0; y < ch; y++) buf.AsSpan(((y0 + y) * w + x0) * 4, cw * 4).CopyTo(px.AsSpan(y * Tile.Stride, cw * 4));
            result[new TileKey(tx, ty)] = TileData.Wrap(px);
        }
        return result;
    }

    /// <summary>
    /// Resizes a BGRA buffer with a separable tent filter on premultiplied values: bilinear when enlarging, an area
    /// average (no aliasing) when shrinking.
    /// </summary>
    public static byte[] Resize(byte[] src, int w, int h, int nw, int nh)
    {
        var pre = new float[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            float a = src[i * 4 + 3] / 255f;
            pre[i * 4] = src[i * 4] / 255f * a; pre[i * 4 + 1] = src[i * 4 + 1] / 255f * a; pre[i * 4 + 2] = src[i * 4 + 2] / 255f * a; pre[i * 4 + 3] = a;
        }
        var horiz = Pass(pre, w, h, nw, horizontal: true);
        var both = Pass(horiz, nw, h, nh, horizontal: false);
        var dst = new byte[nw * nh * 4];
        for (int i = 0; i < nw * nh; i++)
        {
            float a = both[i * 4 + 3];
            if (a <= 0) continue;
            dst[i * 4] = BrushMath.ToByte(both[i * 4] / a); dst[i * 4 + 1] = BrushMath.ToByte(both[i * 4 + 1] / a);
            dst[i * 4 + 2] = BrushMath.ToByte(both[i * 4 + 2] / a); dst[i * 4 + 3] = BrushMath.ToByte(a);
        }
        return dst;
    }

    private static float[] Pass(float[] src, int w, int h, int n, bool horizontal)
    {
        int len = horizontal ? w : h, other = horizontal ? h : w;
        var dst = horizontal ? new float[n * h * 4] : new float[w * n * 4];
        double scale = (double)n / len, support = Math.Max(1, 1 / scale);
        for (int o = 0; o < n; o++)
        {
            double center = (o + 0.5) / scale;
            int lo = (int)Math.Floor(center - support), hi = (int)Math.Ceiling(center + support);
            var weights = new List<(int I, float W)>();
            double total = 0;
            for (int i = lo; i <= hi; i++)
            {
                double wgt = Math.Max(0, 1 - Math.Abs(i + 0.5 - center) / support);
                if (wgt <= 0) continue;
                weights.Add((Math.Clamp(i, 0, len - 1), (float)wgt));
                total += wgt;
            }
            for (int k = 0; k < other; k++)
            {
                float b = 0, g = 0, r = 0, a = 0;
                foreach (var (i, wgt) in weights)
                {
                    int s = horizontal ? (k * w + i) * 4 : (i * w + k) * 4;
                    b += src[s] * wgt; g += src[s + 1] * wgt; r += src[s + 2] * wgt; a += src[s + 3] * wgt;
                }
                int d = horizontal ? (k * n + o) * 4 : (o * w + k) * 4;
                float inv = (float)(1 / total);
                dst[d] = b * inv; dst[d + 1] = g * inv; dst[d + 2] = r * inv; dst[d + 3] = a * inv;
            }
        }
        return dst;
    }
}
