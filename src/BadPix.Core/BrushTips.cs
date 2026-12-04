namespace BadPix.Core;

/// <summary>
/// A brush tip image: coverage 0..1 on a square grid (<see cref="Size"/>², a power of two) with a mip chain, so a small
/// dab of a big tip doesn't sparkle. The edge is always empty, so sampling outside the tip gives 0.
///
/// Sampling is written out by hand (<see cref="Sample"/>: bilinear within a level, linear between two levels) and the
/// shader does exactly the same with Load(), instead of the GPU's own filtering (which rounds its weights to 8 bits):
/// GPU and CPU then agree to float precision, which the tests check.
/// </summary>
public sealed class BrushTip
{
    public string Id { get; }
    public string Name { get; }
    public int Size { get; }
    /// <summary>Mip levels, level 0 first; level k is (Size >> k)².</summary>
    public IReadOnlyList<float[]> Levels { get; }

    private BrushTip(string id, string name, float[] level0, int size)
    {
        Id = id; Name = name; Size = size;
        var levels = new List<float[]> { level0 };
        for (int s = size; s > 1; s /= 2)
        {
            var src = levels[^1];
            int n = s / 2;
            var dst = new float[n * n];
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                dst[y * n + x] = (src[2 * y * s + 2 * x] + src[2 * y * s + 2 * x + 1] + src[(2 * y + 1) * s + 2 * x] + src[(2 * y + 1) * s + 2 * x + 1]) / 4;
            levels.Add(dst);
        }
        Levels = levels;
    }

    /// <summary>Which mip level to read for a dab of <paramref name="radius"/> pixels (≈ one texel per pixel).</summary>
    public float LodFor(float radius) => Math.Clamp(MathF.Log2(Size / MathF.Max(2 * radius, 1)), 0, Levels.Count - 1);

    /// <summary>Coverage at tip coordinates (u, v) in 0..1 (outside: 0), bilinear, blended between two mip levels.</summary>
    public float Sample(float u, float v, float lod)
    {
        if (u <= 0 || v <= 0 || u >= 1 || v >= 1) return 0;
        int l0 = (int)lod, l1 = Math.Min(l0 + 1, Levels.Count - 1);
        float a = Bilinear(l0, u, v);
        float t = lod - l0;
        return t <= 0 || l1 == l0 ? a : a + (Bilinear(l1, u, v) - a) * t;
    }

    private float Bilinear(int level, float u, float v)
    {
        int n = Size >> level;
        var p = Levels[level];
        float fx = u * n - 0.5f, fy = v * n - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        float At(int x, int y) => x < 0 || y < 0 || x >= n || y >= n ? 0 : p[y * n + x];
        float top = At(x0, y0) + (At(x0 + 1, y0) - At(x0, y0)) * tx;
        float bottom = At(x0, y0 + 1) + (At(x0 + 1, y0 + 1) - At(x0, y0 + 1)) * tx;
        return top + (bottom - top) * ty;
    }

    // ------------------------------------------------------------------ the built-in tips (generated: same every time)

    private static readonly Dictionary<string, BrushTip> Cache = [];

    /// <summary>The tip with this id, or null for "round" (the procedural round tip needs no image).</summary>
    public static BrushTip? Get(string? id)
    {
        if (id is null or "round") return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(id, out var t)) return t;
            t = id switch
            {
                "chalk" => Make(id, "Chalk", 128, Chalk),
                "bristles" => Make(id, "Bristles", 128, Bristles),
                "splatter" => Make(id, "Splatter", 128, Splatter),
                _ => throw new ArgumentException($"There's no brush tip called '{id}'."),
            };
            Cache[id] = t;
            return t;
        }
    }

    public static readonly string[] BuiltIn = ["round", "chalk", "bristles", "splatter"];

    private static BrushTip Make(string id, string name, int size, Func<float, float, float> f)
    {
        var px = new float[size * size];
        for (int y = 1; y < size - 1; y++)          // the outermost ring stays empty
        for (int x = 1; x < size - 1; x++)
        {
            float u = (x + 0.5f) / size * 2 - 1, v = (y + 0.5f) / size * 2 - 1;   // -1..1
            px[y * size + x] = Math.Clamp(f(u, v), 0, 1);
        }
        return new BrushTip(id, name, px, size);
    }

    /// <summary>A rough disc: a ragged edge and speckled inside, like chalk or charcoal on its side.</summary>
    private static float Chalk(float u, float v)
    {
        float r = MathF.Sqrt(u * u + v * v);
        float ragged = 0.78f + 0.12f * Noise.Fbm(MathF.Atan2(v, u) * 2.5f + 10, 3.7f, 3);
        float edge = BrushMath.Saturate((ragged - r) * 14);
        float speckle = 0.45f + 0.55f * Noise.Fbm(u * 9 + 3, v * 9 + 7, 3);
        return edge * BrushMath.Saturate(speckle * 1.4f - 0.1f);
    }

    /// <summary>A row of soft bristle dots, thicker in the middle: drag it along and it leaves streaks.</summary>
    private static float Bristles(float u, float v)
    {
        float c = 0;
        for (int i = 0; i < 16; i++)
        {
            float bx = -0.82f + 1.64f * i / 15 + 0.04f * (Noise.Hash(i, 3) - 0.5f);
            float by = 0.22f * (Noise.Hash(i, 7) - 0.5f);
            float br = 0.05f + 0.035f * Noise.Hash(i, 11) + 0.03f * (1 - MathF.Abs(bx));
            float d = MathF.Sqrt((u - bx) * (u - bx) + (v - by) * (v - by));
            c = MathF.Max(c, (0.6f + 0.4f * Noise.Hash(i, 13)) * BrushMath.Saturate((br - d) / br * 2.2f));
        }
        return c;
    }

    /// <summary>Drops of different sizes, most near the middle.</summary>
    private static float Splatter(float u, float v)
    {
        float c = 0;
        for (int i = 0; i < 34; i++)
        {
            float ang = Noise.Hash(i, 1) * MathF.Tau, dist = 0.82f * MathF.Pow(Noise.Hash(i, 2), 0.7f);
            float bx = MathF.Cos(ang) * dist, by = MathF.Sin(ang) * dist;
            float br = 0.025f + 0.11f * MathF.Pow(Noise.Hash(i, 5), 3) * (1 - dist * 0.6f);
            float d = MathF.Sqrt((u - bx) * (u - bx) + (v - by) * (v - by));
            c = MathF.Max(c, BrushMath.Saturate((br - d) * 60));
        }
        return c;
    }
}

/// <summary>
/// A paper or canvas texture, tiling seamlessly (<see cref="Size"/>²): the stroke shows more where the grain is high, so
/// pencil and charcoal catch on the bumps. Read with wrap-around bilinear filtering, by hand, like the tips.
/// </summary>
public sealed class Grain
{
    public const int Size = 256;
    public string Id { get; }
    public string Name { get; }
    public float[] Values { get; }

    private Grain(string id, string name, float[] v) { Id = id; Name = name; Values = v; }

    /// <summary>Grain at document position (x, y) for a given scale (1 = one texel per pixel), 0..1.</summary>
    public float Sample(float x, float y, float scale)
    {
        float fx = x / scale - 0.5f, fy = y / scale - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        float At(int xx, int yy) => Values[(yy & (Size - 1)) * Size + (xx & (Size - 1))];
        float top = At(x0, y0) + (At(x0 + 1, y0) - At(x0, y0)) * tx;
        float bottom = At(x0, y0 + 1) + (At(x0 + 1, y0 + 1) - At(x0, y0 + 1)) * tx;
        return top + (bottom - top) * ty;
    }

    /// <summary>How much of the stroke shows at a point: 1 − strength × (1 − grain).</summary>
    public static float Factor(Grain? g, float x, float y, float scale, float strength) =>
        g == null || strength <= 0 ? 1 : 1 - strength * (1 - g.Sample(x, y, scale));

    private static readonly Dictionary<string, Grain> Cache = [];

    public static Grain? Get(string? id)
    {
        if (id == null) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(id, out var g)) return g;
            g = id switch
            {
                "paper" => Make(id, "Paper", (x, y) => 0.15f + 0.85f * Noise.PeriodicFbm(x, y, 32, 4)),
                "canvas" => Make(id, "Canvas", Canvas),
                _ => throw new ArgumentException($"There's no grain called '{id}'."),
            };
            Cache[id] = g;
            return g;
        }
    }

    public static readonly string[] BuiltIn = ["paper", "canvas"];

    private static Grain Make(string id, string name, Func<int, int, float> f)
    {
        var v = new float[Size * Size];
        for (int y = 0; y < Size; y++) for (int x = 0; x < Size; x++) v[y * Size + x] = Math.Clamp(f(x, y), 0, 1);
        return new Grain(id, name, v);
    }

    /// <summary>A woven look: two sets of threads over and under, with a little noise.</summary>
    private static float Canvas(int x, int y)
    {
        const float period = 8;   // 256 / 8 = 32 threads: tiles seamlessly
        float a = MathF.Sin(x / period * MathF.Tau), b = MathF.Sin(y / period * MathF.Tau);
        bool over = ((int)(x / period) + (int)(y / period)) % 2 == 0;
        float weave = over ? 0.5f + 0.5f * MathF.Abs(b) : 0.5f + 0.5f * MathF.Abs(a);
        return 0.25f + 0.6f * weave + 0.15f * Noise.PeriodicFbm(x, y, 64, 2);
    }
}

/// <summary>Small deterministic noise (no Random: the textures must never change between runs or versions).</summary>
internal static class Noise
{
    public static float Hash(int a, int b)
    {
        uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u;
        h ^= h >> 15; h *= 0x2C1B3C6Du; h ^= h >> 12; h *= 0x297A2D39u; h ^= h >> 15;
        return (h & 0xFFFFFF) / (float)0x1000000;
    }

    private static float Value(float x, float y)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float tx = x - x0, ty = y - y0;
        tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
        float a = Hash(x0, y0), b = Hash(x0 + 1, y0), c = Hash(x0, y0 + 1), d = Hash(x0 + 1, y0 + 1);
        return a + (b - a) * tx + (c - a) * ty + (a - b - c + d) * tx * ty;
    }

    public static float Fbm(float x, float y, int octaves)
    {
        float s = 0, amp = 0.5f, total = 0;
        for (int i = 0; i < octaves; i++) { s += amp * Value(x, y); total += amp; x *= 2.03f; y *= 2.03f; amp *= 0.5f; }
        return s / total;
    }

    /// <summary>Value noise that repeats every <see cref="Grain.Size"/> pixels (cells of <paramref name="cell"/>).</summary>
    public static float PeriodicFbm(int x, int y, int cell, int octaves)
    {
        float s = 0, amp = 0.5f, total = 0;
        for (int i = 0; i < octaves; i++, cell /= 2, amp *= 0.5f)
        {
            if (cell < 1) break;
            int period = Grain.Size / cell;
            float fx = (float)x / cell, fy = (float)y / cell;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
            float H(int a, int b) => Hash((a % period + period) % period + i * 1000, (b % period + period) % period);
            float aa = H(x0, y0), bb = H(x0 + 1, y0), cc = H(x0, y0 + 1), dd = H(x0 + 1, y0 + 1);
            s += amp * (aa + (bb - aa) * tx + (cc - aa) * ty + (aa - bb - cc + dd) * tx * ty);
            total += amp;
        }
        return s / total;
    }
}
