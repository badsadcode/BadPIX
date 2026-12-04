using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace BadPix.Core;

/// <summary>A point of a curve, both 0..1.</summary>
public readonly record struct CurvePoint(float X, float Y);

/// <summary>
/// What an adjustment layer does to the colours below it. Settings are immutable: every edit makes a new one, which is
/// what undo keeps. The type names below ("levels", "curves", …) are saved in .badpix files: never rename, only add.
///
/// Two families, both mirrored in Shaders/Canvas.hlsl:
/// * per-channel adjustments (everything except hue/saturation) are baked into a lookup table of
///   <see cref="AdjustmentMath.LutSize"/> entries per channel, read with linear interpolation on CPU and GPU alike;
/// * hue/saturation works on the colour as a whole (HSL) and runs as maths with three parameters.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(LevelsAdjustment), "levels")]
[JsonDerivedType(typeof(CurvesAdjustment), "curves")]
[JsonDerivedType(typeof(HueSaturationAdjustment), "hueSaturation")]
[JsonDerivedType(typeof(ExposureAdjustment), "exposure")]
[JsonDerivedType(typeof(ColorBalanceAdjustment), "colorBalance")]
[JsonDerivedType(typeof(BrightnessContrastAdjustment), "brightnessContrast")]
[JsonDerivedType(typeof(InvertAdjustment), "invert")]
public abstract record Adjustment
{
    /// <summary>Shown in the Layers panel and menus ("Levels").</summary>
    [JsonIgnore] public abstract string Title { get; }

    /// <summary>All seven, with their defaults (which change nothing, except Invert), in menu order.</summary>
    public static IReadOnlyList<Adjustment> Defaults { get; } =
    [
        new BrightnessContrastAdjustment(), new LevelsAdjustment(), new CurvesAdjustment(), new ExposureAdjustment(),
        new HueSaturationAdjustment(), new ColorBalanceAdjustment(), new InvertAdjustment(),
    ];
}

/// <summary>Input black/white points, midtone gamma, output black/white points (all 0..1 except gamma, 0.1..10).</summary>
public sealed record LevelsAdjustment(float InBlack = 0, float InWhite = 1, float Gamma = 1, float OutBlack = 0, float OutWhite = 1) : Adjustment
{
    public override string Title => "Levels";
}

/// <summary>
/// A curve for all channels (applied first), then one per channel. Each runs through its points with a smooth
/// monotone curve (no overshoot); flat beyond the first and last point. Null = straight line.
/// </summary>
public sealed record CurvesAdjustment(
    IReadOnlyList<CurvePoint>? Master = null, IReadOnlyList<CurvePoint>? Red = null,
    IReadOnlyList<CurvePoint>? Green = null, IReadOnlyList<CurvePoint>? Blue = null) : Adjustment
{
    public override string Title => "Curves";
    public static readonly IReadOnlyList<CurvePoint> Straight = [new(0, 0), new(1, 1)];
}

/// <summary>Hue shift in degrees (−180..180); saturation and lightness −1..1 (0 = unchanged).</summary>
public sealed record HueSaturationAdjustment(float Hue = 0, float Saturation = 0, float Lightness = 0) : Adjustment
{
    public override string Title => "Hue / Saturation";
}

/// <summary>Like a camera, in linear light: exposure in stops (−5..5), offset (−0.5..0.5), gamma (0.1..10).</summary>
public sealed record ExposureAdjustment(float Exposure = 0, float Offset = 0, float Gamma = 1) : Adjustment
{
    public override string Title => "Exposure";
}

/// <summary>
/// Pushes shadows, midtones and highlights towards a colour. Each tone has three sliders, −1..1: cyan ↔ red,
/// magenta ↔ green, yellow ↔ blue (X, Y, Z).
/// </summary>
public sealed record ColorBalanceAdjustment(
    float ShadowsR = 0, float ShadowsG = 0, float ShadowsB = 0,
    float MidtonesR = 0, float MidtonesG = 0, float MidtonesB = 0,
    float HighlightsR = 0, float HighlightsG = 0, float HighlightsB = 0) : Adjustment
{
    public override string Title => "Colour balance";
}

/// <summary>Brightness and contrast, both −1..1 (0 = unchanged).</summary>
public sealed record BrightnessContrastAdjustment(float Brightness = 0, float Contrast = 0) : Adjustment
{
    public override string Title => "Brightness / Contrast";
}

/// <summary>Negative.</summary>
public sealed record InvertAdjustment : Adjustment
{
    public override string Title => "Invert";
}

/// <summary>
/// The maths of adjustments (CPU reference). Shaders/Canvas.hlsl must stay identical (AdjustLut, HueSat): tests compare.
/// Colours are straight-alpha 0..1, sRGB-encoded, like everywhere else in the compositor.
/// </summary>
public static class AdjustmentMath
{
    /// <summary>Entries per channel in a lookup table. 1024 keeps 8-bit (and later 16-bit) results within a level.</summary>
    public const int LutSize = 1024;

    private static readonly ConditionalWeakTable<Adjustment, float[]> Luts = [];

    /// <summary>
    /// The lookup table of a per-channel adjustment: <see cref="LutSize"/> entries of (R, G, B), interleaved (3 floats
    /// each). Null for hue/saturation. Cached per settings object (settings never change).
    /// </summary>
    public static float[]? Lut(Adjustment a)
    {
        if (a is HueSaturationAdjustment) return null;
        return Luts.GetValue(a, Build);
    }

    private static float[] Build(Adjustment a)
    {
        var lut = new float[LutSize * 3];
        Func<float, float>[] f = a switch
        {
            LevelsAdjustment l => Same(v => Levels(l, v)),
            CurvesAdjustment c => CurvesChannels(c),
            ExposureAdjustment e => Same(v => Exposure(e, v)),
            ColorBalanceAdjustment b =>
            [
                v => Balance(v, b.ShadowsR, b.MidtonesR, b.HighlightsR),
                v => Balance(v, b.ShadowsG, b.MidtonesG, b.HighlightsG),
                v => Balance(v, b.ShadowsB, b.MidtonesB, b.HighlightsB),
            ],
            BrightnessContrastAdjustment bc => Same(v => BrightnessContrast(bc, v)),
            InvertAdjustment => Same(v => 1 - v),
            _ => throw new NotSupportedException(a.GetType().Name),
        };
        for (int i = 0; i < LutSize; i++)
        {
            float v = i / (float)(LutSize - 1);
            for (int c = 0; c < 3; c++) lut[i * 3 + c] = Math.Clamp(f[c](v), 0f, 1f);
        }
        return lut;
    }

    private static Func<float, float>[] Same(Func<float, float> f) => [f, f, f];

    /// <summary>Reads a table with linear interpolation (the GPU does exactly this).</summary>
    public static float Sample(float[] lut, int channel, float v)
    {
        float x = Math.Clamp(v, 0f, 1f) * (LutSize - 1);
        int i = Math.Min((int)x, LutSize - 2);
        float t = x - i;
        float a = lut[i * 3 + channel], b = lut[(i + 1) * 3 + channel];
        return a + (b - a) * t;
    }

    /// <summary>The adjusted colour (straight alpha unchanged, so only RGB).</summary>
    public static (float R, float G, float B) Apply(Adjustment a, float r, float g, float b)
    {
        if (a is HueSaturationAdjustment hs) return HueSat(hs, r, g, b);
        var lut = Lut(a)!;
        return (Sample(lut, 0, r), Sample(lut, 1, g), Sample(lut, 2, b));
    }

    // ------------------------------------------------------------------ per-channel functions (baked into tables)

    public static float Levels(LevelsAdjustment l, float v)
    {
        float range = MathF.Max(l.InWhite - l.InBlack, 1e-4f);
        v = Math.Clamp((v - l.InBlack) / range, 0f, 1f);
        v = MathF.Pow(v, 1 / Math.Clamp(l.Gamma, 0.1f, 10f));
        return l.OutBlack + v * (l.OutWhite - l.OutBlack);
    }

    public static float Exposure(ExposureAdjustment e, float v)
    {
        float lin = SrgbToLinear(v) * MathF.Pow(2, e.Exposure) + e.Offset;
        lin = MathF.Pow(MathF.Max(lin, 0), 1 / Math.Clamp(e.Gamma, 0.1f, 10f));
        return LinearToSrgb(Math.Min(lin, 1f));
    }

    public static float SrgbToLinear(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    public static float LinearToSrgb(float v) => v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;

    /// <summary>
    /// Colour balance for one channel: the three tone ranges overlap softly (shadows below about a third, highlights
    /// above two thirds); a full slider moves that range by up to 0.35.
    /// </summary>
    public static float Balance(float v, float shadows, float midtones, float highlights)
    {
        const float a = 0.25f, b = 1 / 3f, scale = 0.35f;
        float ws = Math.Clamp((b - v) / a + 0.5f, 0f, 1f);
        float wh = Math.Clamp((v - (1 - b)) / a + 0.5f, 0f, 1f);
        float wm = Math.Clamp((v - b) / a + 0.5f, 0f, 1f) * Math.Clamp(((1 - b) - v) / a + 0.5f, 0f, 1f);
        return v + scale * (shadows * ws + midtones * wm + highlights * wh);
    }

    public static float BrightnessContrast(BrightnessContrastAdjustment bc, float v)
    {
        float br = Math.Clamp(bc.Brightness, -1f, 1f), co = Math.Clamp(bc.Contrast, -1f, 1f);
        v = br >= 0 ? v + (1 - v) * br * 0.5f : v * (1 + br * 0.5f);
        float k = co >= 0 ? 1 / (1 - 0.99f * co) : 1 + co;
        return (v - 0.5f) * k + 0.5f;
    }

    private static Func<float, float>[] CurvesChannels(CurvesAdjustment c)
    {
        var master = Spline(c.Master);
        var r = Spline(c.Red); var g = Spline(c.Green); var b = Spline(c.Blue);
        return [v => r(master(v)), v => g(master(v)), v => b(master(v))];
    }

    /// <summary>
    /// A monotone cubic (Fritsch–Carlson) through the points, sorted by X; flat outside them. Monotone means it never
    /// overshoots between points, so a gentle S-curve stays gentle.
    /// </summary>
    public static Func<float, float> Spline(IReadOnlyList<CurvePoint>? points)
    {
        if (points == null || points.Count < 2) return v => v;
        var p = points.OrderBy(q => q.X).ToArray();
        int n = p.Length;
        var d = new float[n - 1];          // secant slopes
        for (int i = 0; i < n - 1; i++) d[i] = (p[i + 1].Y - p[i].Y) / MathF.Max(p[i + 1].X - p[i].X, 1e-6f);
        var m = new float[n];              // tangents
        m[0] = d[0]; m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0) { m[i] = m[i + 1] = 0; continue; }
            float a = m[i] / d[i], b = m[i + 1] / d[i], s = a * a + b * b;
            if (s > 9) { float t = 3 / MathF.Sqrt(s); m[i] = t * a * d[i]; m[i + 1] = t * b * d[i]; }
        }
        return v =>
        {
            if (v <= p[0].X) return p[0].Y;
            if (v >= p[n - 1].X) return p[n - 1].Y;
            int i = 0;
            while (v > p[i + 1].X) i++;
            float h = MathF.Max(p[i + 1].X - p[i].X, 1e-6f), t = (v - p[i].X) / h, t2 = t * t, t3 = t2 * t;
            return (2 * t3 - 3 * t2 + 1) * p[i].Y + (t3 - 2 * t2 + t) * h * m[i] + (-2 * t3 + 3 * t2) * p[i + 1].Y + (t3 - t2) * h * m[i + 1];
        };
    }

    // ------------------------------------------------------------------ hue / saturation (maths, mirrored in HLSL)

    public static (float R, float G, float B) HueSat(HueSaturationAdjustment a, float r, float g, float b)
    {
        var (h, s, l) = RgbToHsl(r, g, b);
        h += a.Hue / 360f;
        h -= MathF.Floor(h);
        s = Math.Clamp(s * (1 + a.Saturation), 0f, 1f);
        (r, g, b) = HslToRgb(h, s, l);
        float k = a.Lightness;
        if (k > 0) { r += (1 - r) * k; g += (1 - g) * k; b += (1 - b) * k; }
        else if (k < 0) { r *= 1 + k; g *= 1 + k; b *= 1 + k; }
        return (Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
    }

    public static (float H, float S, float L) RgbToHsl(float r, float g, float b)
    {
        float max = MathF.Max(r, MathF.Max(g, b)), min = MathF.Min(r, MathF.Min(g, b));
        float l = (max + min) / 2, c = max - min;
        if (c <= 1e-6f) return (0, 0, l);
        float s = c / (1 - MathF.Abs(2 * l - 1));
        float h = max == r ? (g - b) / c : max == g ? (b - r) / c + 2 : (r - g) / c + 4;
        h /= 6;
        if (h < 0) h += 1;
        return (h, Math.Clamp(s, 0f, 1f), l);
    }

    public static (float R, float G, float B) HslToRgb(float h, float s, float l)
    {
        float c = (1 - MathF.Abs(2 * l - 1)) * s;
        float Ch(float n)
        {
            float k = (n + h * 12) % 12;
            return l - c / 2 * MathF.Max(-1, MathF.Min(MathF.Min(k - 3, 9 - k), 1));
        }
        return (Ch(0), Ch(8), Ch(4));
    }

    /// <summary>
    /// An adjustment layer over the backdrop: the adjusted colour is mixed in with the layer's blend mode, faded by
    /// <paramref name="t"/> (opacity × mask). Transparency is never changed: adjustments only recolour what's there.
    /// </summary>
    public static (float R, float G, float B, float A) Composite((float R, float G, float B, float A) acc, Adjustment a, BlendMode mode, float t)
    {
        if (acc.A <= 0 || t <= 0) return acc;
        var (r, g, b) = Apply(a, acc.R, acc.G, acc.B);
        float Mix(float cb, float cs) => cb + (BlendMath.Channel(mode, cb, cs) - cb) * t;
        return (Mix(acc.R, r), Mix(acc.G, g), Mix(acc.B, b), acc.A);
    }
}
