namespace BadPix.Core;

/// <summary>Making selections from shapes and pixels, and reshaping them (feather, grow, shrink). CPU, tested.</summary>
public static class SelectionOps
{
    // ------------------------------------------------------------------ shapes

    /// <summary>Rectangle between two corners (document coordinates; pixel x covers [x, x+1)).</summary>
    public static Selection Rectangle(int width, int height, double x0, double y0, double x1, double y1) =>
        Polygon(width, height, [(Math.Min(x0, x1), Math.Min(y0, y1)), (Math.Max(x0, x1), Math.Min(y0, y1)),
                                (Math.Max(x0, x1), Math.Max(y0, y1)), (Math.Min(x0, x1), Math.Max(y0, y1))]);

    /// <summary>Ellipse inside the rectangle between two corners, with smooth (anti-aliased) edges.</summary>
    public static Selection Ellipse(int width, int height, double x0, double y0, double x1, double y1) =>
        Polygon(width, height, EllipsePoints(x0, y0, x1, y1));

    public static List<(double X, double Y)> EllipsePoints(double x0, double y0, double x1, double y1)
    {
        double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, rx = Math.Abs(x1 - x0) / 2, ry = Math.Abs(y1 - y0) / 2;
        int n = Math.Clamp((int)(Math.PI * (rx + ry)), 32, 2048); // ~ one point per 2 px of perimeter
        var pts = new List<(double, double)>(n);
        for (int i = 0; i < n; i++)
        {
            double a = i * 2 * Math.PI / n;
            pts.Add((cx + rx * Math.Cos(a), cy + ry * Math.Sin(a)));
        }
        return pts;
    }

    /// <summary>
    /// Fills a closed polygon (lasso, polygon lasso; self-intersections follow the even-odd rule). Edges are
    /// anti-aliased: 4 sub-rows per pixel, exact coverage along each sub-row.
    /// </summary>
    public static Selection Polygon(int width, int height, IReadOnlyList<(double X, double Y)> pts)
    {
        var tiles = new Dictionary<TileKey, byte[]>();
        if (pts.Count < 3) return Selection.FromValues(width, height, []);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        int rowStart = Math.Max(0, (int)Math.Floor(minY)), rowEnd = Math.Min(height - 1, (int)Math.Ceiling(maxY));
        double minX = Math.Max(0, pts.Min(p => p.X)), maxX = Math.Min(width, pts.Max(p => p.X));
        if (rowEnd < rowStart || maxX <= minX) return Selection.FromValues(width, height, []);
        int colStart = (int)Math.Floor(minX), colEnd = Math.Min(width - 1, (int)Math.Ceiling(maxX));
        var cover = new float[colEnd - colStart + 2];
        var xs = new List<double>();
        const int Sub = 4;

        for (int y = rowStart; y <= rowEnd; y++)
        {
            Array.Clear(cover);
            for (int s = 0; s < Sub; s++)
            {
                double sy = y + (s + 0.5) / Sub;
                xs.Clear();
                for (int i = 0; i < pts.Count; i++)
                {
                    var (ax, ay) = pts[i];
                    var (bx, by) = pts[(i + 1) % pts.Count];
                    if ((ay <= sy && by > sy) || (by <= sy && ay > sy))
                        xs.Add(ax + (sy - ay) / (by - ay) * (bx - ax));
                }
                xs.Sort();
                for (int i = 0; i + 1 < xs.Count; i += 2) AddSpan(cover, colStart, Math.Max(0, xs[i]), Math.Min(width, xs[i + 1]), 1f / Sub);
            }
            int ty = y / Tile.Size, ly = y % Tile.Size;
            for (int x = colStart; x <= colEnd; x++)
            {
                float c = cover[x - colStart];
                if (c <= 0) continue;
                var key = new TileKey(x / Tile.Size, ty);
                if (!tiles.TryGetValue(key, out var v)) tiles[key] = v = new byte[Tile.Size * Tile.Size];
                v[ly * Tile.Size + x % Tile.Size] = (byte)Math.Round(Math.Min(1, c) * 255);
            }
        }
        return Selection.FromValues(width, height, tiles);
    }

    private static void AddSpan(float[] cover, int colStart, double x0, double x1, float weight)
    {
        if (x1 <= x0) return;
        int a = (int)Math.Floor(x0), b = (int)Math.Floor(x1);
        if (a == b) { Add(cover, colStart, a, (float)(x1 - x0) * weight); return; }
        Add(cover, colStart, a, (float)(a + 1 - x0) * weight);
        for (int x = a + 1; x < b; x++) Add(cover, colStart, x, weight);
        Add(cover, colStart, b, (float)(x1 - b) * weight);
    }

    private static void Add(float[] cover, int colStart, int x, float w)
    {
        int i = x - colStart;
        if (i >= 0 && i < cover.Length) cover[i] += w;
    }

    // ------------------------------------------------------------------ magic wand

    /// <summary>
    /// Selects pixels similar to the one at (x, y) in a BGRA8 straight-alpha image (the active layer or the visible
    /// image). Similar = every channel, alpha included, within <paramref name="tolerance"/> (0..255).
    /// <paramref name="contiguous"/>: only pixels connected to the start (4-way); otherwise everywhere.
    /// </summary>
    public static Selection MagicWand(int width, int height, Func<int, int, (byte B, byte G, byte R, byte A)> pixel,
        int x, int y, int tolerance, bool contiguous)
    {
        var tiles = new Dictionary<TileKey, byte[]>();
        if (x < 0 || y < 0 || x >= width || y >= height) return Selection.FromValues(width, height, tiles);
        var seed = pixel(x, y);
        bool Similar((byte B, byte G, byte R, byte A) p)
        {
            // Fully transparent pixels count as the same whatever colour they hold.
            if (p.A == 0 && seed.A == 0) return true;
            return Math.Abs(p.B - seed.B) <= tolerance && Math.Abs(p.G - seed.G) <= tolerance &&
                   Math.Abs(p.R - seed.R) <= tolerance && Math.Abs(p.A - seed.A) <= tolerance;
        }
        void Mark(int px, int py)
        {
            var k = new TileKey(px / Tile.Size, py / Tile.Size);
            if (!tiles.TryGetValue(k, out var v)) tiles[k] = v = new byte[Tile.Size * Tile.Size];
            v[(py % Tile.Size) * Tile.Size + px % Tile.Size] = 255;
        }
        if (!contiguous)
        {
            for (int py = 0; py < height; py++)
            for (int px = 0; px < width; px++)
                if (Similar(pixel(px, py))) Mark(px, py);
            return Selection.FromValues(width, height, tiles);
        }
        // Scanline flood fill: fills whole horizontal runs, queues the rows above and below.
        var visited = new bool[(long)width * height];
        var stack = new Stack<(int X, int Y)>();
        stack.Push((x, y));
        while (stack.Count > 0)
        {
            var (sx, sy) = stack.Pop();
            long row = (long)sy * width;
            if (visited[row + sx] || !Similar(pixel(sx, sy))) continue;
            int l = sx, r = sx;
            while (l > 0 && !visited[row + l - 1] && Similar(pixel(l - 1, sy))) l--;
            while (r < width - 1 && !visited[row + r + 1] && Similar(pixel(r + 1, sy))) r++;
            for (int px = l; px <= r; px++) { visited[row + px] = true; Mark(px, sy); }
            foreach (int ny in new[] { sy - 1, sy + 1 })
            {
                if (ny < 0 || ny >= height) continue;
                long nrow = (long)ny * width;
                // One seed per run of similar, unvisited pixels in the row above/below this span.
                for (int px = l; px <= r; px++)
                {
                    if (visited[nrow + px] || !Similar(pixel(px, ny))) continue;
                    stack.Push((px, ny));
                    while (px < r && !visited[nrow + px + 1] && Similar(pixel(px + 1, ny))) px++;
                }
            }
        }
        return Selection.FromValues(width, height, tiles);
    }

    // ------------------------------------------------------------------ reshaping (whole canvas, CPU)

    private static byte[] ToFull(Selection s)
    {
        var full = new byte[s.Width * s.Height];
        foreach (var (k, _) in s.Tiles)
        {
            var v = s.Values(k);
            int x0 = k.X * Tile.Size, y0 = k.Y * Tile.Size;
            int w = Math.Min(Tile.Size, s.Width - x0), h = Math.Min(Tile.Size, s.Height - y0);
            for (int y = 0; y < h; y++) Array.Copy(v, y * Tile.Size, full, (y0 + y) * s.Width + x0, w);
        }
        return full;
    }

    private static Selection? FromFull(int width, int height, byte[] full)
    {
        var tiles = new List<KeyValuePair<TileKey, byte[]>>();
        for (int ty = 0; ty < Tile.CountFor(height); ty++)
        for (int tx = 0; tx < Tile.CountFor(width); tx++)
        {
            int x0 = tx * Tile.Size, y0 = ty * Tile.Size;
            int w = Math.Min(Tile.Size, width - x0), h = Math.Min(Tile.Size, height - y0);
            var v = new byte[Tile.Size * Tile.Size];
            for (int y = 0; y < h; y++) Array.Copy(full, (y0 + y) * width + x0, v, y * Tile.Size, w);
            tiles.Add(new(new TileKey(tx, ty), v));
        }
        var s = Selection.FromValues(width, height, tiles);
        return s.IsEmpty ? null : s;
    }

    /// <summary>Softens the edge: a Gaussian-like blur (three box blurs) of the given radius in pixels.</summary>
    public static Selection? Feather(Selection s, double radius)
    {
        if (radius <= 0) return s;
        var a = ToFull(s).Select(b => (float)b).ToArray();
        // Three box blurs of width w approximate a Gaussian with σ ≈ radius / 2.
        double sigma = radius / 2;
        int box = Math.Max(1, (int)Math.Round(Math.Sqrt(12 * sigma * sigma / 3 + 1)));
        int r = box / 2;
        var tmp = new float[a.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(a, tmp, s.Width, s.Height, r);
            BoxV(tmp, a, s.Width, s.Height, r);
        }
        return FromFull(s.Width, s.Height, a.Select(f => (byte)Math.Clamp(Math.Round(f), 0, 255)).ToArray());
    }

    private static void BoxH(float[] src, float[] dst, int w, int h, int r)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            double sum = 0;
            for (int x = -r; x <= r; x++) sum += src[row + Math.Clamp(x, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (float)(sum / (2 * r + 1));
                sum += src[row + Math.Min(w - 1, x + r + 1)] - src[row + Math.Max(0, x - r)];
            }
        }
    }

    private static void BoxV(float[] src, float[] dst, int w, int h, int r)
    {
        for (int x = 0; x < w; x++)
        {
            double sum = 0;
            for (int y = -r; y <= r; y++) sum += src[Math.Clamp(y, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (float)(sum / (2 * r + 1));
                sum += src[Math.Min(h - 1, y + r + 1) * w + x] - src[Math.Max(0, y - r) * w + x];
            }
        }
    }

    /// <summary>Grows (positive) or shrinks (negative) the selection by a number of pixels (square neighbourhood).</summary>
    public static Selection? GrowShrink(Selection s, int pixels)
    {
        if (pixels == 0) return s;
        var a = ToFull(s);
        var tmp = new byte[a.Length];
        bool grow = pixels > 0;
        int r = Math.Abs(pixels);
        MinMaxH(a, tmp, s.Width, s.Height, r, grow);
        MinMaxV(tmp, a, s.Width, s.Height, r, grow);
        return FromFull(s.Width, s.Height, a);
    }

    // Sliding-window max/min with a monotonic deque: O(n) whatever the radius.
    private static void MinMaxH(byte[] src, byte[] dst, int w, int h, int r, bool max)
    {
        var dq = new int[w];
        for (int y = 0; y < h; y++)
        {
            int row = y * w, head = 0, tail = 0;
            for (int x = 0; x < w + r; x++)
            {
                if (x < w)
                {
                    byte v = src[row + x];
                    while (tail > head && (max ? src[row + dq[tail - 1]] <= v : src[row + dq[tail - 1]] >= v)) tail--;
                    dq[tail++] = x;
                }
                int c = x - r;
                if (c < 0) continue;
                while (dq[head] < c - r) head++;
                dst[row + c] = src[row + dq[head]];
            }
        }
    }

    private static void MinMaxV(byte[] src, byte[] dst, int w, int h, int r, bool max)
    {
        var dq = new int[h];
        for (int x = 0; x < w; x++)
        {
            int head = 0, tail = 0;
            for (int y = 0; y < h + r; y++)
            {
                if (y < h)
                {
                    byte v = src[y * w + x];
                    while (tail > head && (max ? src[dq[tail - 1] * w + x] <= v : src[dq[tail - 1] * w + x] >= v)) tail--;
                    dq[tail++] = y;
                }
                int c = y - r;
                if (c < 0) continue;
                while (dq[head] < c - r) head++;
                dst[c * w + x] = src[dq[head] * w + x];
            }
        }
    }
}
