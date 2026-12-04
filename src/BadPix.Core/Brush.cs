namespace BadPix.Core;

public enum BrushMode { Paint, Erase }

/// <summary>
/// A brush: its tip, how it lays dabs, and how it responds to the pen. Size in document pixels; most of the rest 0..1.
/// Presets are just named settings (<see cref="BrushLibrary"/>).
/// </summary>
public sealed record BrushSettings
{
    /// <summary>The preset name this brush came from (shown in the options bar).</summary>
    public string Name { get; init; } = "Hard round";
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
    /// <summary>Paint colour, 8-bit values in the document's colour space.</summary>
    public (byte R, byte G, byte B) Color { get; init; } = (0, 0, 0);

    // ---- tip shape
    /// <summary>The tip: "round" (procedural, uses <see cref="Hardness"/>) or an image tip (<see cref="BrushTip"/>).</summary>
    public string Tip { get; init; } = "round";
    /// <summary>Tip angle in degrees.</summary>
    public float Angle { get; init; }
    /// <summary>1 = as drawn, smaller = squashed across (a flat marker).</summary>
    public float Roundness { get; init; } = 1f;
    /// <summary>The tip turns with the direction of the stroke (on top of <see cref="Angle"/>).</summary>
    public bool FollowStroke { get; init; }

    // ---- randomness (the same every time for the same stroke: seeded per stroke)
    /// <summary>Each dab up to this much smaller.</summary>
    public float SizeJitter { get; init; }
    /// <summary>Each dab turned by up to ± this × 180°.</summary>
    public float AngleJitter { get; init; }
    /// <summary>Each dab moved sideways by up to ± this × the diameter.</summary>
    public float Scatter { get; init; }

    // ---- paper
    /// <summary>A paper or canvas texture the paint catches on (<see cref="Core.Grain"/>), or null.</summary>
    public string? Grain { get; init; }
    /// <summary>Grain size: 1 = one texel per pixel.</summary>
    public float GrainScale { get; init; } = 1f;
    /// <summary>0 = no grain, 1 = paint only on the bumps.</summary>
    public float GrainStrength { get; init; }

    public const float MinSize = 1, MaxSize = 2000;
}

/// <summary>One stamp of the brush tip in document coordinates. Angle in radians; roundness 1 = as drawn.</summary>
public readonly record struct Dab(float X, float Y, float Radius, float Hardness, float Flow, float Angle = 0, float Roundness = 1);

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

    /// <summary>
    /// How much a dab covers the point (px, py) (a pixel centre): the point is turned into the tip's own frame (angle,
    /// roundness), then either the procedural round tip or the tip image is read. Shaders/Canvas.hlsl (DabCoverage)
    /// does the same; tests compare.
    /// </summary>
    public static float DabCoverage(in Dab d, BrushTip? tip, float lod, float px, float py)
    {
        float dx = px - d.X, dy = py - d.Y;
        float c = MathF.Cos(d.Angle), s = MathF.Sin(d.Angle);
        float lx = dx * c + dy * s, ly = (dy * c - dx * s) / d.Roundness;
        if (tip == null) return Coverage(MathF.Sqrt(lx * lx + ly * ly), d.Radius, d.Hardness);
        return tip.Sample(lx / (2 * d.Radius) + 0.5f, ly / (2 * d.Radius) + 0.5f, lod);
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
public sealed class StrokeBuilder(BrushSettings brush, int seed = 1)
{
    private readonly Random _rng = new(seed);
    private bool _started;
    private float _dirAngle;   // direction of travel (radians), for tips that follow the stroke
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
        _dirAngle = (float)Math.Atan2(dy, dx);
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

    private Dab MakeDab(double x, double y, float p, bool hasPressure)
    {
        // Three random numbers per dab, always, so a stroke's randomness doesn't depend on which settings are on.
        float r1 = (float)_rng.NextDouble(), r2 = (float)_rng.NextDouble(), r3 = (float)_rng.NextDouble();
        float radius = RadiusFor(p, hasPressure) * (1 - Brush.SizeJitter * r1);
        float angle = Brush.Angle * MathF.PI / 180 + (Brush.FollowStroke ? _dirAngle : 0) + Brush.AngleJitter * MathF.PI * (2 * r2 - 1);
        float side = Brush.Scatter * 2 * radius * (2 * r3 - 1);   // sideways to the direction of travel
        x += -MathF.Sin(_dirAngle) * side;
        y += MathF.Cos(_dirAngle) * side;
        return new Dab((float)x, (float)y, MathF.Max(radius, 0.5f), Brush.Hardness, Brush.Flow * (Brush.PressureFlow && hasPressure ? p : 1f),
            angle, Math.Clamp(Brush.Roundness, 0.05f, 1f));
    }
}

/// <summary>The brushes BadPIX comes with. Picking one keeps the colour; everything else comes from the preset.</summary>
public static class BrushLibrary
{
    public static readonly IReadOnlyList<BrushSettings> All =
    [
        new() { Name = "Hard round", Size = 24, Hardness = 0.9f, Spacing = 0.1f },
        new() { Name = "Soft round", Size = 80, Hardness = 0f, Flow = 0.5f, Spacing = 0.08f },
        new() { Name = "Airbrush", Size = 120, Hardness = 0f, Flow = 0.06f, Spacing = 0.04f, PressureSize = false, PressureFlow = true },
        new() { Name = "Pencil", Size = 4, Hardness = 0.75f, Spacing = 0.08f, MinSizeFraction = 0.5f, PressureFlow = true,
                Grain = "paper", GrainScale = 0.5f, GrainStrength = 0.6f },
        new() { Name = "Ink", Size = 10, Hardness = 1f, Spacing = 0.05f, MinSizeFraction = 0.1f, Smoothing = 0.25f },
        new() { Name = "Marker", Size = 28, Hardness = 0.85f, Opacity = 0.8f, Flow = 0.7f, Spacing = 0.05f, Roundness = 0.28f, Angle = 45,
                PressureSize = false },
        new() { Name = "Charcoal", Tip = "chalk", Size = 36, Spacing = 0.12f, AngleJitter = 1f, Scatter = 0.04f, PressureFlow = true,
                MinSizeFraction = 0.6f, Grain = "paper", GrainScale = 1f, GrainStrength = 0.75f },
        new() { Name = "Chalk", Tip = "chalk", Size = 48, Spacing = 0.15f, AngleJitter = 1f, SizeJitter = 0.2f, MinSizeFraction = 0.7f,
                Grain = "canvas", GrainScale = 1f, GrainStrength = 0.45f },
        new() { Name = "Bristle", Tip = "bristles", Size = 40, Flow = 0.55f, Spacing = 0.04f, FollowStroke = true, Angle = 90,
                MinSizeFraction = 0.5f, PressureFlow = true },
        new() { Name = "Splatter", Tip = "splatter", Size = 90, Spacing = 0.7f, AngleJitter = 1f, SizeJitter = 0.5f, Scatter = 0.5f,
                PressureSize = false },
        new() { Name = "Textured", Size = 60, Hardness = 0.3f, Flow = 0.6f, Spacing = 0.08f, Grain = "canvas", GrainScale = 1.5f,
                GrainStrength = 0.7f, PressureFlow = true },
    ];

    /// <summary>A preset applied to the current brush: everything from the preset, the colour and mode kept.</summary>
    public static BrushSettings Apply(BrushSettings current, BrushSettings preset) =>
        preset with { Color = current.Color, Mode = current.Mode };
}
