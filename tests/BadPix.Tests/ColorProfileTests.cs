using BadPix.Core;

namespace BadPix.Tests;

public class ColorProfileTests
{
    private const string WindowsColorDir = @"C:\Windows\System32\spool\drivers\color";

    [Fact]
    public void Built_in_srgb_has_the_textbook_d50_matrix()
    {
        // The sRGB → XYZ (D50, Bradford) matrix as published (Lindbloom). He uses D50 = (0.96422, 1, 0.82521), ICC files
        // use (0.9642, 1, 0.8249): a few ten-thousandths apart.
        double[,] expected = { { 0.4360747, 0.3850649, 0.1430804 }, { 0.2225045, 0.7168786, 0.0606169 }, { 0.0139322, 0.0971045, 0.7141733 } };
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) Assert.InRange(ColorProfile.Srgb.ToXyz[i, j] - expected[i, j], -5e-4, 5e-4);
    }

    [Fact]
    public void Built_in_profiles_survive_writing_and_reading_as_icc()
    {
        foreach (var p in ColorProfile.BuiltIn)
        {
            var back = ColorProfile.Parse(p.IccBytes);
            Assert.True(back.SameAs(p), p.Name);
            Assert.Equal(p.Name, back.Name);
        }
        Assert.False(ColorProfile.DisplayP3.SameAs(ColorProfile.Srgb));
    }

    [Fact]
    public void Windows_own_srgb_profile_reads_as_srgb()
    {
        string path = Path.Combine(WindowsColorDir, "sRGB Color Space Profile.icm");
        if (!File.Exists(path)) return;   // not on every machine
        var p = ColorProfile.Parse(File.ReadAllBytes(path));
        Assert.True(p.IsSrgb);
    }

    [Fact]
    public void Every_installed_rgb_monitor_profile_either_reads_or_is_refused_clearly()
    {
        if (!Directory.Exists(WindowsColorDir)) return;
        foreach (var f in Directory.GetFiles(WindowsColorDir, "*.ic?"))
        {
            try
            {
                var p = ColorProfile.Parse(File.ReadAllBytes(f));
                var t = new ColorTransform(p, ColorProfile.Srgb);
                var (r, g, b) = t.Apply(1, 1, 1);
                Assert.InRange(r, 0.97, 1.0); Assert.InRange(g, 0.97, 1.0); Assert.InRange(b, 0.97, 1.0);   // white stays white
            }
            catch (NotSupportedException) { }   // a CMYK or look-up table profile: refused with a reason
        }
    }

    [Fact]
    public void Srgb_red_in_display_p3_has_the_known_value()
    {
        // CSS Color 4: sRGB red is color(display-p3 0.9175 0.2003 0.1386).
        var (r, g, b) = new ColorTransform(ColorProfile.Srgb, ColorProfile.DisplayP3).Apply(1, 0, 0);
        Assert.Equal(0.9175, r, 2); Assert.Equal(0.2003, g, 2); Assert.Equal(0.1386, b, 2);
    }

    [Fact]
    public void The_fast_8_bit_path_matches_the_exact_maths()
    {
        // Note: 8-bit colours converted into a wider space and back can lose a lot (exact maths: up to 12 levels on a
        // nearly black channel next to a bright one, since the wide space has coarser steps). That's what 16-bit is for;
        // here we only check that the fast path does what the maths says.
        foreach (var (from, to) in new[] { (ColorProfile.Srgb, ColorProfile.AdobeRgb), (ColorProfile.DisplayP3, ColorProfile.Srgb), (ColorProfile.AdobeRgb, ColorProfile.DisplayP3) })
        {
            var t = new ColorTransform(from, to);
            var px = new byte[4 * 4096];
            new Random(7).NextBytes(px);
            for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            var orig = (byte[])px.Clone();
            t.ApplyBgra(px);
            for (int i = 0; i < px.Length; i += 4)
            {
                var (r, g, b) = t.Apply(orig[i + 2] / 255.0, orig[i + 1] / 255.0, orig[i] / 255.0);
                Assert.InRange(px[i + 2] - r * 255, -1, 1);
                Assert.InRange(px[i + 1] - g * 255, -1, 1);
                Assert.InRange(px[i] - b * 255, -1, 1);
            }
        }
    }

    [Fact]
    public void Same_colours_mean_nothing_to_do()
    {
        var t = new ColorTransform(ColorProfile.Srgb, ColorProfile.Parse(ColorProfile.Srgb.IccBytes));
        Assert.True(t.IsIdentity);
        var px = new byte[] { 10, 20, 30, 255 };
        t.ApplyBgra(px);
        Assert.Equal([10, 20, 30, 255], px);
    }

    [Fact]
    public void Curves_decode_and_encode_back()
    {
        foreach (var c in new[] { ToneCurve.Srgb, ToneCurve.Gamma(2.2), ToneCurve.Gamma(1.8) })
            for (int v = 0; v <= 255; v++)
                Assert.InRange(c.Encode(c.Decode(v / 255.0)) * 255 - v, -0.5, 0.5);
    }
}
