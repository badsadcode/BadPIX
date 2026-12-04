using System.Buffers.Binary;
using System.Text;

namespace BadPix.Core;

/// <summary>
/// One channel's tone curve of an ICC profile: stored (encoded) value 0..1 → linear light 0..1. A pure gamma, a sampled
/// table, or an ICC parametric curve (types 0–4).
/// </summary>
public sealed class ToneCurve
{
    private readonly double _gamma;
    private readonly double[]? _table;
    private readonly double[]? _para;   // ICC parametricCurveType: function type, then g, a, b, c, d, e, f
    private double[]? _inverse;         // linear → encoded, sampled on a cube-root scale (see Encode)

    private ToneCurve(double gamma, double[]? table, double[]? para) { _gamma = gamma; _table = table; _para = para; }

    public static ToneCurve Gamma(double g) => new(g, null, null);
    public static ToneCurve Table(double[] t) => new(1, t, null);
    public static ToneCurve Parametric(int type, params double[] p) => new(1, null, [type, .. p]);

    /// <summary>The sRGB curve (IEC 61966-2-1), as ICC parametric type 3.</summary>
    public static ToneCurve Srgb { get; } = Parametric(3, 2.4, 1 / 1.055, 0.055 / 1.055, 1 / 12.92, 0.04045);

    public bool IsIdentity => _table == null && _para == null && _gamma == 1;

    /// <summary>Stored value → linear light.</summary>
    public double Decode(double x)
    {
        x = Math.Clamp(x, 0, 1);
        if (_table is { } t)
        {
            if (t.Length == 1) return t[0];
            double f = x * (t.Length - 1);
            int i = Math.Min((int)f, t.Length - 2);
            return t[i] + (t[i + 1] - t[i]) * (f - i);
        }
        if (_para is { } p)
        {
            double g = p[1];
            double a = p.Length > 2 ? p[2] : 1, b = p.Length > 3 ? p[3] : 0, c = p.Length > 4 ? p[4] : 0;
            double d = p.Length > 5 ? p[5] : 0, e = p.Length > 6 ? p[6] : 0, f = p.Length > 7 ? p[7] : 0;
            double Pow(double v) => v <= 0 ? 0 : Math.Pow(v, g);
            return (int)p[0] switch
            {
                0 => Pow(x),
                1 => x >= -b / a ? Pow(a * x + b) : 0,
                2 => x >= -b / a ? Pow(a * x + b) + c : c,
                3 => x >= d ? Pow(a * x + b) : c * x,
                4 => x >= d ? Pow(a * x + b) + e : c * x + f,
                _ => x,
            };
        }
        return Math.Pow(x, _gamma);
    }

    /// <summary>Entries of the inverse table. Sampled on a cube-root scale of linear light, so the steep dark end is fine.</summary>
    public const int InverseSize = 4096;

    /// <summary>
    /// Linear light → stored value: the inverse curve as a table (found by bisection, since tables and parametric curves
    /// have no general closed-form inverse). Entry i holds the stored value for linear (i / (N−1))³.
    /// </summary>
    public double[] InverseTable()
    {
        if (_inverse != null) return _inverse;
        var inv = new double[InverseSize];
        for (int i = 0; i < InverseSize; i++)
        {
            double u = i / (double)(InverseSize - 1), y = u * u * u, lo = 0, hi = 1;
            for (int k = 0; k < 40; k++)
            {
                double mid = (lo + hi) / 2;
                if (Decode(mid) < y) lo = mid; else hi = mid;
            }
            inv[i] = (lo + hi) / 2;
        }
        return _inverse = inv;
    }

    /// <summary>Linear light → stored value (through <see cref="InverseTable"/>; the GPU reads the same table).</summary>
    public double Encode(double y)
    {
        var t = InverseTable();
        double f = Math.Cbrt(Math.Clamp(y, 0, 1)) * (InverseSize - 1);
        int i = Math.Min((int)f, InverseSize - 2);
        return t[i] + (t[i + 1] - t[i]) * (f - i);
    }

    internal bool SameAs(ToneCurve o)
    {
        for (int i = 0; i <= 32; i++) if (Math.Abs(Decode(i / 32.0) - o.Decode(i / 32.0)) > 2e-4) return false;
        return true;
    }
}

/// <summary>
/// An RGB colour profile of the "matrix and curves" kind (ICC): per-channel tone curves to linear light, then a 3×3
/// matrix to CIE XYZ relative to D50 (the ICC connection space). That covers sRGB, Display P3, Adobe RGB, ProPhoto and
/// almost every monitor profile. Profiles built from look-up tables (some printer and calibration profiles) are not read
/// here: <see cref="Parse"/> refuses them, and the image code falls back to Windows' own conversion.
///
/// A document keeps the profile it was opened with (its pixels stay as stored), the display converts to the monitor's
/// profile, and exports embed it (docs/ARCHITECTURE.md, increment 4a).
/// </summary>
public sealed class ColorProfile
{
    private ColorProfile(string name, double[,] toXyz, ToneCurve[] curves, byte[]? bytes)
    {
        Name = name; ToXyz = toXyz; Curves = curves; _bytes = bytes;
    }

    public string Name { get; }
    /// <summary>Linear RGB → XYZ (D50), row-major.</summary>
    public double[,] ToXyz { get; }
    /// <summary>R, G, B tone curves.</summary>
    public IReadOnlyList<ToneCurve> Curves { get; }
    private byte[]? _bytes;

    /// <summary>The ICC file for this profile (as read, or written by BadPIX for the built-in ones).</summary>
    public byte[] IccBytes => _bytes ??= IccWriter.Write(this);

    // ------------------------------------------------------------------ the built-in ones

    /// <summary>The ICC connection space white. Declared before the built-in profiles: they need it when created.</summary>
    public static readonly double[] D50 = [0.9642, 1.0, 0.8249];

    public static readonly ColorProfile Srgb = FromPrimaries("sRGB IEC61966-2.1", (0.64, 0.33), (0.30, 0.60), (0.15, 0.06), (0.3127, 0.3290), ToneCurve.Srgb);
    public static readonly ColorProfile DisplayP3 = FromPrimaries("Display P3", (0.680, 0.320), (0.265, 0.690), (0.150, 0.060), (0.3127, 0.3290), ToneCurve.Srgb);
    public static readonly ColorProfile AdobeRgb = FromPrimaries("Adobe RGB (1998)", (0.64, 0.33), (0.21, 0.71), (0.15, 0.06), (0.3127, 0.3290), ToneCurve.Gamma(563 / 256.0));

    /// <summary>The profiles offered in the Image menu.</summary>
    public static IReadOnlyList<ColorProfile> BuiltIn { get; } = [Srgb, DisplayP3, AdobeRgb];

    /// <summary>
    /// A profile from chromaticities: primaries and white (xy), adapted to D50 with the Bradford transform, the way ICC
    /// profiles store them.
    /// </summary>
    public static ColorProfile FromPrimaries(string name, (double x, double y) r, (double x, double y) g, (double x, double y) b,
        (double x, double y) white, ToneCurve curve)
    {
        static double[] Xyz((double x, double y) c) => [c.x / c.y, 1, (1 - c.x - c.y) / c.y];
        var P = new double[3, 3];
        var cols = new[] { Xyz(r), Xyz(g), Xyz(b) };
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) P[i, j] = cols[j][i];
        var S = Mat.Mul(Mat.Inverse(P), Xyz(white));
        var M = new double[3, 3];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) M[i, j] = P[i, j] * S[j];
        var adapted = Mat.Mul(Mat.Bradford(Xyz(white), D50), M);
        // As stored in an ICC file (s15Fixed16), so a built-in profile and the same profile read from a file are equal.
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) adapted[i, j] = Math.Round(adapted[i, j] * 65536) / 65536;
        return new ColorProfile(name, adapted, [curve, curve, curve], null);
    }

    /// <summary>Same colours (matrix and curves), whatever the name.</summary>
    public bool SameAs(ColorProfile o)
    {
        if (ReferenceEquals(this, o)) return true;
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) if (Math.Abs(ToXyz[i, j] - o.ToXyz[i, j]) > 2e-3) return false;
        for (int c = 0; c < 3; c++) if (!Curves[c].SameAs(o.Curves[c])) return false;
        return true;
    }

    public bool IsSrgb => SameAs(Srgb);

    public override string ToString() => Name;

    // ------------------------------------------------------------------ reading ICC files

    /// <summary>Reads an RGB matrix/curves ICC profile. Throws <see cref="NotSupportedException"/> for other kinds.</summary>
    public static ColorProfile Parse(byte[] icc)
    {
        if (icc.Length < 132 || Encoding.ASCII.GetString(icc, 36, 4) != "acsp") throw new InvalidDataException("Not an ICC colour profile.");
        if (Encoding.ASCII.GetString(icc, 16, 4) != "RGB ") throw new NotSupportedException("Only RGB colour profiles are supported.");
        string pcs = Encoding.ASCII.GetString(icc, 20, 4);
        if (pcs != "XYZ ") throw new NotSupportedException("This profile connects through Lab (a look-up table profile), which BadPIX doesn't read itself.");
        int n = (int)BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128));
        var tags = new Dictionary<string, (int Off, int Len)>();
        for (int i = 0; i < n && 132 + 12 * i + 12 <= icc.Length; i++)
        {
            var e = icc.AsSpan(132 + 12 * i);
            tags[Encoding.ASCII.GetString(icc, 132 + 12 * i, 4)] = ((int)BinaryPrimitives.ReadUInt32BigEndian(e[4..]), (int)BinaryPrimitives.ReadUInt32BigEndian(e[8..]));
        }
        foreach (var t in new[] { "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC" })
            if (!tags.ContainsKey(t)) throw new NotSupportedException("This profile has no matrix and curves (it is a look-up table profile).");
        ReadOnlySpan<byte> Tag(string sig)
        {
            var (off, len) = tags[sig];
            if (off < 0 || len < 8 || off + len > icc.Length) throw new InvalidDataException($"The profile's '{sig}' tag is damaged.");
            return icc.AsSpan(off, len);
        }
        double S15(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadInt32BigEndian(s[at..]) / 65536.0;
        var m = new double[3, 3];
        string[] xyz = ["rXYZ", "gXYZ", "bXYZ"];
        for (int c = 0; c < 3; c++)
        {
            var t = Tag(xyz[c]);
            if (Encoding.ASCII.GetString(t[..4]) != "XYZ ") throw new InvalidDataException("Bad colorant tag.");
            for (int k = 0; k < 3; k++) m[k, c] = S15(t, 8 + 4 * k);
        }
        var curves = new[] { "rTRC", "gTRC", "bTRC" }.Select(s => ReadCurve(Tag(s))).ToArray();
        return new ColorProfile(ReadName(icc, tags) ?? "Embedded profile", m, curves, (byte[])icc.Clone());
    }

    private static ToneCurve ReadCurve(ReadOnlySpan<byte> t)
    {
        string type = Encoding.ASCII.GetString(t[..4]);
        if (type == "curv")
        {
            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(t[8..]);
            if (count == 0) return ToneCurve.Gamma(1);
            if (count == 1) return ToneCurve.Gamma(BinaryPrimitives.ReadUInt16BigEndian(t[12..]) / 256.0);
            if (12 + 2 * count > t.Length) throw new InvalidDataException("A tone curve is cut short.");
            var table = new double[count];
            for (int i = 0; i < count; i++) table[i] = BinaryPrimitives.ReadUInt16BigEndian(t[(12 + 2 * i)..]) / 65535.0;
            return ToneCurve.Table(table);
        }
        if (type == "para")
        {
            int fn = BinaryPrimitives.ReadUInt16BigEndian(t[8..]);
            int count = fn switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, 4 => 7, _ => throw new NotSupportedException($"Unknown curve type {fn}.") };
            var p = new double[count];
            for (int i = 0; i < count; i++) p[i] = BinaryPrimitives.ReadInt32BigEndian(t[(12 + 4 * i)..]) / 65536.0;
            return ToneCurve.Parametric(fn, p);
        }
        throw new NotSupportedException($"Tone curves of type '{type}' aren't supported.");
    }

    private static string? ReadName(byte[] icc, Dictionary<string, (int Off, int Len)> tags)
    {
        if (!tags.TryGetValue("desc", out var d) || d.Off + d.Len > icc.Length || d.Len < 12) return null;
        var t = icc.AsSpan(d.Off, d.Len);
        string type = Encoding.ASCII.GetString(t[..4]);
        if (type == "desc")
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(t[8..]);
            if (len <= 0 || 12 + len > t.Length) return null;
            return Encoding.ASCII.GetString(t.Slice(12, len)).TrimEnd('\0').Trim();
        }
        if (type == "mluc")
        {
            int recs = (int)BinaryPrimitives.ReadUInt32BigEndian(t[8..]);
            if (recs < 1 || t.Length < 28) return null;
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(t[20..]), off = (int)BinaryPrimitives.ReadUInt32BigEndian(t[24..]);
            if (off + len > t.Length) return null;
            return Encoding.BigEndianUnicode.GetString(t.Slice(off, len)).TrimEnd('\0').Trim();
        }
        return null;
    }
}

/// <summary>
/// Converting colours from one profile to another (relative colorimetric: white stays white, colours outside the
/// target are clipped). For 8-bit pixels: an exact 256-entry decode table, the 3×3 matrix, and the inverse curve table.
/// Shaders/Canvas.hlsl does the same for the display (decode table, matrix, cube-root inverse table).
/// </summary>
public sealed class ColorTransform
{
    public ColorProfile From { get; }
    public ColorProfile To { get; }
    /// <summary>Linear source RGB → linear target RGB.</summary>
    public double[,] Matrix { get; }
    /// <summary>Same colours: converting would change nothing.</summary>
    public bool IsIdentity { get; }

    private readonly float[][] _decode8 = new float[3][];
    private float[][]? _decode16;   // made on first 16-bit use (256 KB per channel)

    public ColorTransform(ColorProfile from, ColorProfile to)
    {
        From = from; To = to;
        Matrix = Mat.Mul(Mat.Inverse(to.ToXyz), from.ToXyz);
        IsIdentity = from.SameAs(to);
        for (int c = 0; c < 3; c++)
        {
            _decode8[c] = new float[256];
            for (int v = 0; v < 256; v++) _decode8[c][v] = (float)from.Curves[c].Decode(v / 255.0);
            to.Curves[c].InverseTable();
        }
    }

    /// <summary>One colour, channels 0..1.</summary>
    public (double R, double G, double B) Apply(double r, double g, double b)
    {
        double lr = From.Curves[0].Decode(r), lg = From.Curves[1].Decode(g), lb = From.Curves[2].Decode(b);
        var m = Matrix;
        double R = Math.Clamp(m[0, 0] * lr + m[0, 1] * lg + m[0, 2] * lb, 0, 1);
        double G = Math.Clamp(m[1, 0] * lr + m[1, 1] * lg + m[1, 2] * lb, 0, 1);
        double B = Math.Clamp(m[2, 0] * lr + m[2, 1] * lg + m[2, 2] * lb, 0, 1);
        return (To.Curves[0].Encode(R), To.Curves[1].Encode(G), To.Curves[2].Encode(B));
    }

    /// <summary>Converts BGRA8 pixels in place (alpha untouched; fully transparent pixels skipped).</summary>
    public void ApplyBgra(Span<byte> px)
    {
        if (IsIdentity) return;
        var m = Matrix;
        float m00 = (float)m[0, 0], m01 = (float)m[0, 1], m02 = (float)m[0, 2], m10 = (float)m[1, 0], m11 = (float)m[1, 1], m12 = (float)m[1, 2],
              m20 = (float)m[2, 0], m21 = (float)m[2, 1], m22 = (float)m[2, 2];
        var cr = To.Curves[0]; var cg = To.Curves[1]; var cb = To.Curves[2];
        var (dr, dg, db) = (_decode8[0], _decode8[1], _decode8[2]);
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            if (px[i + 3] == 0) continue;
            float lb = db[px[i]], lg = dg[px[i + 1]], lr = dr[px[i + 2]];
            float R = Math.Clamp(m00 * lr + m01 * lg + m02 * lb, 0f, 1f);
            float G = Math.Clamp(m10 * lr + m11 * lg + m12 * lb, 0f, 1f);
            float B = Math.Clamp(m20 * lr + m21 * lg + m22 * lb, 0f, 1f);
            px[i + 2] = (byte)Math.Round(cr.Encode(R) * 255);
            px[i + 1] = (byte)Math.Round(cg.Encode(G) * 255);
            px[i] = (byte)Math.Round(cb.Encode(B) * 255);
        }
    }

    /// <summary>Decode entries per channel in <see cref="GpuTables"/>.</summary>
    public const int GpuDecodeSize = 1024;

    /// <summary>
    /// For the display shader: one table of (R, G, B, 0) entries, first <see cref="GpuDecodeSize"/> decode entries (stored →
    /// linear, read with linear interpolation), then <see cref="ToneCurve.InverseSize"/> encode entries (linear → stored, on
    /// the cube-root scale), and the matrix (row-major).
    /// </summary>
    public (float[] Table, float[] Matrix) GpuTables()
    {
        var t = new float[(GpuDecodeSize + ToneCurve.InverseSize) * 4];
        for (int i = 0; i < GpuDecodeSize; i++)
            for (int c = 0; c < 3; c++) t[i * 4 + c] = (float)From.Curves[c].Decode(i / (double)(GpuDecodeSize - 1));
        for (int c = 0; c < 3; c++)
        {
            var inv = To.Curves[c].InverseTable();
            for (int i = 0; i < ToneCurve.InverseSize; i++) t[(GpuDecodeSize + i) * 4 + c] = (float)inv[i];
        }
        var m = new float[9];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i * 3 + j] = (float)Matrix[i, j];
        return (t, m);
    }

    /// <summary>Converts RGBA16 pixels in place (alpha untouched; fully transparent pixels skipped).</summary>
    public void ApplyRgba16(Span<ushort> px)
    {
        if (IsIdentity) return;
        if (_decode16 == null)
        {
            var d = new float[3][];
            for (int c = 0; c < 3; c++)
            {
                d[c] = new float[65536];
                for (int v = 0; v < 65536; v++) d[c][v] = (float)From.Curves[c].Decode(v / 65535.0);
            }
            _decode16 = d;
        }
        var m = Matrix;
        float m00 = (float)m[0, 0], m01 = (float)m[0, 1], m02 = (float)m[0, 2], m10 = (float)m[1, 0], m11 = (float)m[1, 1], m12 = (float)m[1, 2],
              m20 = (float)m[2, 0], m21 = (float)m[2, 1], m22 = (float)m[2, 2];
        var cr = To.Curves[0]; var cg = To.Curves[1]; var cb = To.Curves[2];
        var (dr, dg, db) = (_decode16[0], _decode16[1], _decode16[2]);
        for (int i = 0; i + 3 < px.Length; i += 4)
        {
            if (px[i + 3] == 0) continue;
            float lr = dr[px[i]], lg = dg[px[i + 1]], lb = db[px[i + 2]];
            px[i] = Px.Q(cr.Encode(Math.Clamp(m00 * lr + m01 * lg + m02 * lb, 0f, 1f)));
            px[i + 1] = Px.Q(cg.Encode(Math.Clamp(m10 * lr + m11 * lg + m12 * lb, 0f, 1f)));
            px[i + 2] = Px.Q(cb.Encode(Math.Clamp(m20 * lr + m21 * lg + m22 * lb, 0f, 1f)));
        }
    }

    public TileData ApplyTile(TileData t)
    {
        var px = t.Values.ToArray();
        ApplyRgba16(px);
        return TileData.Wrap(px);
    }
}

/// <summary>Small 3×3 matrix helpers (row-major double[3,3]).</summary>
internal static class Mat
{
    public static double[,] Mul(double[,] a, double[,] b)
    {
        var r = new double[3, 3];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) for (int k = 0; k < 3; k++) r[i, j] += a[i, k] * b[k, j];
        return r;
    }

    public static double[] Mul(double[,] a, double[] v) =>
        [a[0, 0] * v[0] + a[0, 1] * v[1] + a[0, 2] * v[2], a[1, 0] * v[0] + a[1, 1] * v[1] + a[1, 2] * v[2], a[2, 0] * v[0] + a[2, 1] * v[1] + a[2, 2] * v[2]];

    public static double[,] Inverse(double[,] m)
    {
        double a = m[0, 0], b = m[0, 1], c = m[0, 2], d = m[1, 0], e = m[1, 1], f = m[1, 2], g = m[2, 0], h = m[2, 1], i = m[2, 2];
        double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
        double det = a * A + b * B + c * C;
        if (Math.Abs(det) < 1e-12) throw new InvalidDataException("The profile's matrix can't be inverted.");
        return new[,]
        {
            { A / det, -(b * i - c * h) / det, (b * f - c * e) / det },
            { B / det, (a * i - c * g) / det, -(a * f - c * d) / det },
            { C / det, -(a * h - b * g) / det, (a * e - b * d) / det },
        };
    }

    /// <summary>Bradford chromatic adaptation from one white (XYZ) to another.</summary>
    public static double[,] Bradford(double[] fromWhite, double[] toWhite)
    {
        var mb = new[,] { { 0.8951, 0.2664, -0.1614 }, { -0.7502, 1.7135, 0.0367 }, { 0.0389, -0.0685, 1.0296 } };
        var s = Mul(mb, fromWhite); var d = Mul(mb, toWhite);
        var scale = new[,] { { d[0] / s[0], 0, 0 }, { 0, d[1] / s[1], 0 }, { 0, 0, d[2] / s[2] } };
        return Mul(Inverse(mb), Mul(scale, mb));
    }
}

/// <summary>Writes a matrix/curves profile as an ICC version 2 file (what BadPIX embeds for its built-in profiles).</summary>
internal static class IccWriter
{
    public static byte[] Write(ColorProfile p)
    {
        var tags = new List<(string Sig, byte[] Data)>
        {
            ("desc", Desc(p.Name)),
            ("cprt", Text("No copyright, use freely")),
            ("wtpt", Xyz(ColorProfile.D50)),
            ("rXYZ", Xyz([p.ToXyz[0, 0], p.ToXyz[1, 0], p.ToXyz[2, 0]])),
            ("gXYZ", Xyz([p.ToXyz[0, 1], p.ToXyz[1, 1], p.ToXyz[2, 1]])),
            ("bXYZ", Xyz([p.ToXyz[0, 2], p.ToXyz[1, 2], p.ToXyz[2, 2]])),
        };
        // One copy when the channels share a curve (the usual case), else one each.
        var r = Curve(p.Curves[0]);
        var g = ReferenceEquals(p.Curves[1], p.Curves[0]) ? r : Curve(p.Curves[1]);
        var bl = ReferenceEquals(p.Curves[2], p.Curves[0]) ? r : ReferenceEquals(p.Curves[2], p.Curves[1]) ? g : Curve(p.Curves[2]);
        tags.Add(("rTRC", r)); tags.Add(("gTRC", g)); tags.Add(("bTRC", bl));

        int offset = 128 + 4 + 12 * tags.Count;
        var body = new MemoryStream();
        var table = new List<(string, int, int)>();
        var shared = new Dictionary<byte[], int>(ReferenceEqualityComparer.Instance);
        foreach (var (sig, data) in tags)
        {
            if (shared.TryGetValue(data, out var at)) { table.Add((sig, at, data.Length)); continue; }   // the three curves share one copy
            int pos = offset + (int)body.Length;
            body.Write(data);
            while (body.Length % 4 != 0) body.WriteByte(0);
            shared[data] = pos;
            table.Add((sig, pos, data.Length));
        }
        int size = offset + (int)body.Length;
        var o = new byte[size];
        var h = o.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(h, (uint)size);
        BinaryPrimitives.WriteUInt32BigEndian(h[8..], 0x02100000);          // version 2.1
        Encoding.ASCII.GetBytes("mntrRGB XYZ ").CopyTo(h[12..]);
        BinaryPrimitives.WriteUInt16BigEndian(h[24..], 2026); BinaryPrimitives.WriteUInt16BigEndian(h[26..], 1); BinaryPrimitives.WriteUInt16BigEndian(h[28..], 1);
        Encoding.ASCII.GetBytes("acspMSFT").CopyTo(h[36..]);
        S15(h[68..], 0.9642); S15(h[72..], 1.0); S15(h[76..], 0.8249);     // illuminant D50
        Encoding.ASCII.GetBytes("BPIX").CopyTo(h[80..]);                    // creator
        BinaryPrimitives.WriteUInt32BigEndian(h[128..], (uint)table.Count);
        for (int i = 0; i < table.Count; i++)
        {
            var e = h[(132 + 12 * i)..];
            Encoding.ASCII.GetBytes(table[i].Item1).CopyTo(e);
            BinaryPrimitives.WriteUInt32BigEndian(e[4..], (uint)table[i].Item2);
            BinaryPrimitives.WriteUInt32BigEndian(e[8..], (uint)table[i].Item3);
        }
        body.ToArray().CopyTo(o, offset);
        return o;
    }

    private static void S15(Span<byte> s, double v) => BinaryPrimitives.WriteInt32BigEndian(s, (int)Math.Round(v * 65536));

    private static byte[] Xyz(double[] v)
    {
        var b = new byte[20];
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(b, 0);
        for (int i = 0; i < 3; i++) S15(b.AsSpan(8 + 4 * i), v[i]);
        return b;
    }

    private static byte[] Curve(ToneCurve c)
    {
        // A 1024-entry table works for any curve and every ICC reader.
        const int n = 1024;
        var b = new byte[12 + 2 * n];
        Encoding.ASCII.GetBytes("curv").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), n);
        for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12 + 2 * i), (ushort)Math.Round(Math.Clamp(c.Decode(i / (n - 1.0)), 0, 1) * 65535));
        return b;
    }

    private static byte[] Text(string s)
    {
        var b = new byte[8 + s.Length + 1];
        Encoding.ASCII.GetBytes("text").CopyTo(b, 0);
        Encoding.ASCII.GetBytes(s).CopyTo(b, 8);
        return b;
    }

    /// <summary>textDescriptionType (v2): ASCII part, empty Unicode and ScriptCode parts.</summary>
    private static byte[] Desc(string s)
    {
        var b = new byte[12 + s.Length + 1 + 4 + 4 + 2 + 1 + 67];
        Encoding.ASCII.GetBytes("desc").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)(s.Length + 1));
        Encoding.ASCII.GetBytes(s).CopyTo(b, 12);
        return b;
    }
}
