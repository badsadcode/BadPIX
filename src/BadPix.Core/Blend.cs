namespace BadPix.Core;

/// <summary>
/// Layer blend modes. Their maths follows the W3C "Compositing and Blending Level 1" specification (separable modes),
/// on the stored sRGB-encoded values ("Encoded" blend space, docs/ARCHITECTURE.md §5.3). The numbers are saved in
/// .badpix files: never renumber, only add.
/// </summary>
public enum BlendMode
{
    Normal = 0,
    Multiply = 1,
    Screen = 2,
    Overlay = 3,
    Darken = 4,
    Lighten = 5,
    ColorDodge = 6,
    ColorBurn = 7,
    HardLight = 8,
    SoftLight = 9,
    Difference = 10,
    Exclusion = 11,
    Add = 12,
    /// <summary>Groups only: the layers inside blend straight onto what's below, as if there were no group.</summary>
    PassThrough = 13,
}

/// <summary>
/// The CPU reference for layer compositing. Shaders/Canvas.hlsl (Blend, CompositeOver) must stay identical: tests compare.
/// Colours are straight-alpha 0..1 on the way in and out; the maths in between is premultiplied.
/// </summary>
public static class BlendMath
{
    /// <summary>Modes a raster layer can use.</summary>
    public static readonly BlendMode[] All = Enum.GetValues<BlendMode>().Where(m => m != BlendMode.PassThrough).ToArray();
    /// <summary>Modes a group can use (pass through first: it's the default).</summary>
    public static readonly BlendMode[] ForGroups = [BlendMode.PassThrough, .. All];

    public static string DisplayName(BlendMode m) => m switch
    {
        BlendMode.ColorDodge => "Colour dodge",
        BlendMode.ColorBurn => "Colour burn",
        BlendMode.HardLight => "Hard light",
        BlendMode.SoftLight => "Soft light",
        BlendMode.Add => "Add (linear dodge)",
        BlendMode.PassThrough => "Pass through",
        _ => m.ToString(),
    };

    /// <summary>B(backdrop, source) for one channel, both 0..1 (W3C definitions).</summary>
    public static float Channel(BlendMode m, float cb, float cs) => m switch
    {
        BlendMode.Multiply => cb * cs,
        BlendMode.Screen => cb + cs - cb * cs,
        BlendMode.Overlay => HardLight(cs, cb),
        BlendMode.Darken => MathF.Min(cb, cs),
        BlendMode.Lighten => MathF.Max(cb, cs),
        BlendMode.ColorDodge => cb <= 0 ? 0 : cs >= 1 ? 1 : MathF.Min(1, cb / (1 - cs)),
        BlendMode.ColorBurn => cb >= 1 ? 1 : cs <= 0 ? 0 : 1 - MathF.Min(1, (1 - cb) / cs),
        BlendMode.HardLight => HardLight(cb, cs),
        BlendMode.SoftLight => SoftLight(cb, cs),
        BlendMode.Difference => MathF.Abs(cb - cs),
        BlendMode.Exclusion => cb + cs - 2 * cb * cs,
        BlendMode.Add => MathF.Min(1, cb + cs),
        _ => cs,
    };

    private static float HardLight(float cb, float cs) => cs <= 0.5f ? cb * 2 * cs : Screen(cb, 2 * cs - 1);
    private static float Screen(float cb, float cs) => cb + cs - cb * cs;

    private static float SoftLight(float cb, float cs)
    {
        if (cs <= 0.5f) return cb - (1 - 2 * cs) * cb * (1 - cb);
        float d = cb <= 0.25f ? ((16 * cb - 12) * cb + 4) * cb : MathF.Sqrt(cb);
        return cb + (2 * cs - 1) * (d - cb);
    }

    /// <summary>
    /// Pass-through groups: the backdrop with the group's layers on it, faded back towards the plain backdrop by
    /// <paramref name="t"/> (group opacity × mask). Interpolated premultiplied, so transparent pixels don't darken.
    /// </summary>
    public static (float R, float G, float B, float A) LerpPremul((float R, float G, float B, float A) a, (float R, float G, float B, float A) b, float t)
    {
        float pa = a.A + (b.A - a.A) * t;
        if (pa <= 0) return (0, 0, 0, 0);
        float P(float ca, float cb) => (ca * a.A + (cb * b.A - ca * a.A) * t) / pa;
        return (P(a.R, b.R), P(a.G, b.G), P(a.B, b.B), pa);
    }

    /// <summary>
    /// Composites a source pixel over a backdrop (both straight alpha 0..1) with a blend mode and layer opacity.
    /// W3C: Cs' = (1 − αb)·Cs + αb·B(Cb, Cs), then source-over.
    /// </summary>
    public static (float R, float G, float B, float A) Over(
        (float R, float G, float B, float A) backdrop, (float R, float G, float B, float A) source, BlendMode mode, float opacity)
    {
        float sa = source.A * opacity;
        if (sa <= 0) return backdrop;
        float ba = backdrop.A;
        float Mix(float cb, float cs) => (1 - ba) * cs + ba * Channel(mode, cb, cs);
        float r = Mix(backdrop.R, source.R), g = Mix(backdrop.G, source.G), b = Mix(backdrop.B, source.B);
        float oa = sa + ba * (1 - sa);
        if (oa <= 0) return (0, 0, 0, 0);
        float k = ba * (1 - sa);
        return ((r * sa + backdrop.R * k) / oa, (g * sa + backdrop.G * k) / oa, (b * sa + backdrop.B * k) / oa, oa);
    }
}
