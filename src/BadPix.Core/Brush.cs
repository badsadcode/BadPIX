namespace BadPix.Core;

public enum BrushMode { Paint, Erase }

/// <summary>Settings of the round brush (increment 1). Size in document pixels; the rest 0..1.</summary>
public sealed record BrushSettings
{
    public float Size { get; init; } = 24;
    /// <summary>Caps how opaque one stroke can get, however many times it crosses itself.</summary>
    public float Opacity { get; init; } = 1f;
    /// <summary>How much each dab adds; low flow builds up gradually within a stroke.</summary>
    public float Flow { get; init; } = 1f;
    /// <summary>1 = hard edge, 0 = soft all the way from the centre.</summary>
    public float Hardness { get; init; } = 0.8f;
    /// <summary>Distance between dabs as a fraction of the diameter.</summary>
    public float Spacing { get; init; } = 0.1f;
    public bool PressureSize { get; init; } = true;
    public bool PressureFlow { get; init; } = false;
    /// <summary>Smallest size at zero pressure, as a fraction of <see cref="Size"/>.</summary>
    public float MinSizeFraction { get; init; } = 0.05f;
    /// <summary>Pressure curve exponent: 1 linear, below 1 softer touch gives more, above 1 needs a firmer press.</summary>
    public float PressureGamma { get; init; } = 1f;
    /// <summary>0 = off (no added delay). Towards 1 = smoother, laggier line.</summary>
    public float Smoothing { get; init; } = 0f;
    public BrushMode Mode { get; init; } = BrushMode.Paint;
    /// <summary>Paint colour, straight sRGB-encoded values (increment 1 has no colour management yet).</summary>
    public (byte R, byte G, byte B) Color { get; init; } = (0, 0, 0);

    public const float MinSize = 1, MaxSize = 2000;
}

/// <summary>One stamp of the brush tip in document coordinates.</summary>
public readonly record struct Dab(float X, float Y, float Radius, float Hardness, float Flow);

/// <summary>
/// The brush maths shared by the GPU shaders and the CPU reference. The HLSL in BadPix.Gpu/Shaders must stay identical:
/// tests compare the two (docs/ARCHITECTURE.md §5.3).
/// </summary>
public static class BrushMath
{
    /// <summary>
    /// How much a dab covers a pixel whose centre is <paramref name="dist"/> pixels from the dab centre. The hard edge
    /// is anti-aliased over one pixel; the soft falloff starts at <paramref name="hardness"/>·radius.
    /// </summary>
    public static float Coverage(float dist, float radius, float hardness)
    {
        float edge = Saturate(radius - dist + 0.5f);
        if (edge <= 0) return 0;
        if (hardness >= 0.999f) return edge;
        float t = dist / Math.Max(radius, 0.5f);
        return edge * (1 - SmoothStep(hardness, 1, t));
    }

    /// <summary>Accumulates a dab into the stroke mask ("build-up": each dab covers part of what's left).</summary>
    public static float Accumulate(float mask, float coverage, float flow) => mask + (1 - mask) * coverage * flow;

    /// <summary>
    /// Merges a stroke into a straight-alpha pixel (components 0..1). Blending happens on the stored (sRGB-encoded) values,
    /// the "Encoded" blend space of ARCHITECTURE.md §5.3. With <paramref name="lockAlpha"/> the pixel keeps its
    /// transparency: paint only recolours what is there, and the eraser does nothing.
    /// </summary>
    public static (float R, float G, float B, float A) Merge(float r, float g, float b, float a, float strokeAlpha, BrushMode mode,
        float cr, float cg, float cb, bool lockAlpha = false)
    {
        if (strokeAlpha <= 0) return (r, g, b, a);
        if (lockAlpha)
        {
            if (mode == BrushMode.Erase || a <= 0) return (r, g, b, a);
            return (r + (cr - r) * strokeAlpha, g + (cg - g) * strokeAlpha, b + (cb - b) * strokeAlpha, a);
        }
        if (mode == BrushMode.Erase) return (r, g, b, a * (1 - strokeAlpha));
        float outA = strokeAlpha + a * (1 - strokeAlpha);
        if (outA <= 0) return (0, 0, 0, 0);
        float k = a * (1 - strokeAlpha);
        return ((cr * strokeAlpha + r * k) / outA, (cg * strokeAlpha + g * k) / outA, (cb * strokeAlpha + b * k) / outA, outA);
    }

    public static float Saturate(float x) => x < 0 ? 0 : x > 1 ? 1 : x;

    public static float SmoothStep(float a, float b, float x)
    {
        float t = Saturate((x - a) / (b - a));
        return t * t * (3 - 2 * t);
    }

    /// <summary>Float 0..1 to an 8-bit value, rounding to nearest (what the GPU does when it writes UNORM).</summary>
    public static byte ToByte(float v) => (byte)MathF.Round(Saturate(v) * 255f, MidpointRounding.ToEven);
}

/// <summary>
/// Turns input samples (in document coordinates) into evenly spaced dabs. Works in document space, so spacing stays
/// right however the view is zoomed or rotated, and fast movements are filled in rather than leaving gaps.
/// </summary>
public sealed class StrokeBuilder(BrushSettings brush)
{
    private bool _started;
    private double _lx, _ly, _sx, _sy;
    private float _lp;
    private double _carry;

    public BrushSettings Brush { get; } = brush;

    /// <summary>Adds a sample (document coordinates, raw pressure 0..1) and returns the dabs it produces.</summary>
    public List<Dab> Add(double x, double y, float pressure, bool hasPressure)
    {
        var dabs = new List<Dab>();
        float p = hasPressure ? MathF.Pow(BrushMath.Saturate(pressure), Brush.PressureGamma) : 1f;

        // Optional smoothing: follow the pen with a "lazy" point. 0 = the point is the pen.
        if (!_started) { _sx = x; _sy = y; }
        else if (Brush.Smoothing > 0)
        {
            double k = 1 - Math.Clamp(Brush.Smoothing, 0, 0.98);
            _sx += (x - _sx) * k; _sy += (y - _sy) * k;
        }
        else { _sx = x; _sy = y; }

        if (!_started)
        {
            _started = true;
            _lx = _sx; _ly = _sy; _lp = p;
            dabs.Add(MakeDab(_sx, _sy, p, hasPressure));
            return dabs;
        }

        double dx = _sx - _lx, dy = _sy - _ly, len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) { _lp = p; return dabs; }
        double pos = 0;
        while (true)
        {
            float pAt = _lp + (p - _lp) * (float)(pos / len);
            double step = StepFor(pAt, hasPressure);
            double next = pos + (step - _carry);
            if (next > len) { _carry += len - pos; break; }
            pos = next;
            _carry = 0;
            float t = (float)(pos / len);
            dabs.Add(MakeDab(_lx + dx * t, _ly + dy * t, _lp + (p - _lp) * t, hasPressure));
        }
        _lx = _sx; _ly = _sy; _lp = p;
        return dabs;
    }

    private float RadiusFor(float p, bool hasPressure)
    {
        float size = Brush.Size * (Brush.PressureSize && hasPressure ? Brush.MinSizeFraction + (1 - Brush.MinSizeFraction) * p : 1f);
        return Math.Max(size * 0.5f, 0.5f);
    }

    private double StepFor(float p, bool hasPressure) => Math.Max(0.5, Brush.Spacing * 2 * RadiusFor(p, hasPressure));

    private Dab MakeDab(double x, double y, float p, bool hasPressure) =>
        new((float)x, (float)y, RadiusFor(p, hasPressure), Brush.Hardness, Brush.Flow * (Brush.PressureFlow && hasPressure ? p : 1f));
}
