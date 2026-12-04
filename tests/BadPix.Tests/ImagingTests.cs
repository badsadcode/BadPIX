using BadPix.Canvas;
using BadPix.Core;
using BadPix.Imaging;

namespace BadPix.Tests;

public class ImagingTests
{
    private static string Temp(string ext) => Path.Combine(Path.GetTempPath(), "badpix-test-" + Guid.NewGuid().ToString("N")[..8] + ext);

    private static Document Gradient()
    {
        // Colour ramps plus a ramp of transparency, 300×200 (crosses a tile edge on one axis).
        var px = new byte[300 * 200 * 4];
        for (int y = 0; y < 200; y++)
        for (int x = 0; x < 300; x++)
        {
            int i = (y * 300 + x) * 4;
            px[i] = (byte)x; px[i + 1] = (byte)y; px[i + 2] = (byte)(x ^ y); px[i + 3] = (byte)(255 - y);
        }
        return Document.FromBgra(300, 200, px);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    public void Lossless_formats_round_trip_exactly_including_transparency(string ext)
    {
        var doc = Gradient();
        string path = Temp(ext);
        try
        {
            ImageFiles.Export(doc, path);
            var back = ImageFiles.Load(path).Document;
            Assert.Equal((300, 200), (back.Width, back.Height));
            var a = doc.ToBgra();
            var b = back.ToBgra();
            // Fully transparent pixels may lose their colour (it's invisible); compare everything else exactly.
            for (int i = 0; i < a.Length; i += 4)
            {
                Assert.Equal(a[i + 3], b[i + 3]);
                if (a[i + 3] == 0) continue;
                Assert.True(a.AsSpan(i, 3).SequenceEqual(b.AsSpan(i, 3)), $"pixel {i / 4 % 300},{i / 4 / 300}");
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Jpeg_is_flattened_on_white_and_close_to_the_original()
    {
        var doc = Document.CreateBlank(64, 64, null);
        doc.ActiveLayer.Tiles.Set(new TileKey(0, 0), TileData.Solid(0, 0, 255, 128)); // half-transparent red
        string path = Temp(".jpg");
        try
        {
            ImageFiles.Export(doc, path, jpegQuality: 100);
            var (b, g, r, a) = ImageFiles.Load(path).Document.PixelAt(32, 32);
            Assert.Equal(255, a);
            Assert.InRange(r, 250, 255);   // red over white
            Assert.InRange(g, 122, 132);   // half of white left
            Assert.InRange(b, 122, 132);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Export_never_leaves_temp_files_and_replaces_the_target()
    {
        string path = Temp(".png");
        try
        {
            File.WriteAllText(path, "old");
            ImageFiles.Export(Gradient(), path);
            Assert.NotEqual("old", File.ReadAllText(path)[..3]);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".tmp-*"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Garbage_files_are_refused_with_a_readable_reason()
    {
        string path = Temp(".png");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);
            var ex = Assert.ThrowsAny<Exception>(() => ImageFiles.Load(path));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Himetric_pen_positions_map_to_sub_pixel_screen_positions()
    {
        // A 152.4 × 95.25 mm tablet (HIMETRIC units) mapped onto a 1920×1200 screen at x = 1920 (second monitor).
        var (x, y) = PointerMath.HimetricToScreen(7620, 4762, (0, 0, 15240, 9525), (1920, 0, 1920, 1200));
        Assert.Equal(1920 + 960, x, 3);
        Assert.Equal(599.937, y, 3); // 4762 · 1200 / 9525: not rounded to a whole pixel
    }

    [Fact]
    public void WinTab_orientation_converts_to_tilt()
    {
        var (tx, ty) = PointerMath.WinTabTilt(0, 900);  // upright
        Assert.Equal(0, tx, 3);
        Assert.Equal(0, ty, 3);
        (tx, ty) = PointerMath.WinTabTilt(900, 450);    // leaning 45° towards +x (azimuth 90°)
        Assert.Equal(45, tx, 1);
        Assert.Equal(0, ty, 1);
    }
}
