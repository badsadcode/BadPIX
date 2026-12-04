using System.IO.Compression;
using System.Text;
using BadPix.Core;
using BadPix.Gpu;
using BadPix.Imaging;
using BadPix.ProjectIO;

namespace BadPix.Tests;

/// <summary>Increment 4b: pixels are 16 bits per channel, and that has to be worth something.</summary>
public class SixteenBitTests
{
    /// <summary>A smooth dark ramp with values between the 8-bit steps.</summary>
    private static ushort[] Ramp(int w, int h)
    {
        var v = new ushort[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            v[i] = (ushort)(x * 40 + y); v[i + 1] = (ushort)(x * 23); v[i + 2] = (ushort)(3000 + x * 7); v[i + 3] = Px.Max;
        }
        return v;
    }

    [Fact]
    public void A_wide_gamut_round_trip_that_cost_12_levels_at_8_bits_is_now_lossless_in_8_bit_terms()
    {
        var doc = new Document(256, 64);
        var layer = new Layer("photo");
        var px = new byte[256 * 64 * 4];
        new Random(7).NextBytes(px);
        for (int i = 3; i < px.Length; i += 4) px[i] = 255;
        Document.LayerFromBgra(layer.Tiles, 256, 64, px);
        doc.AddLayerRaw(layer);
        var before = doc.ToBgra();
        doc.History.Push(ProfileOps.Convert(doc, ColorProfile.AdobeRgb)!);
        doc.History.Push(ProfileOps.Convert(doc, ColorProfile.Srgb)!);
        var after = doc.ToBgra();
        for (int i = 0; i < before.Length; i++) Assert.InRange(after[i] - before[i], -1, 1);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    public void Sixteen_bit_exports_come_back_value_for_value(string ext)
    {
        string path = Path.Combine(Path.GetTempPath(), "badpix-16-" + Guid.NewGuid().ToString("N")[..8] + ext);
        try
        {
            var ramp = Ramp(200, 30);
            ImageFiles.Export(200, 30, ramp, path, sixteenBit: true);
            var doc = ImageFiles.Load(path).Document;
            Assert.Equal(ramp, doc.LayerToRgba16(doc.Layers[0]));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Eight_bit_exports_round_to_8_bits()
    {
        string path = Path.Combine(Path.GetTempPath(), "badpix-8-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        try
        {
            var ramp = Ramp(200, 30);
            ImageFiles.Export(200, 30, ramp, path);
            var back = ImageFiles.Load(path).Document;
            Assert.Equal(ReferenceCompositor.ToBgra8(ramp), back.ToBgra());
            Assert.All(back.LayerToRgba16(back.Layers[0]), v => Assert.Equal(0, v % 257));   // exactly 8-bit values
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_gpu_composite_keeps_16_bits_and_matches_the_cpu()
    {
        var ramp = Ramp(300, 40);
        var doc = Document.FromRgba16(300, 40, ramp);
        doc.AddLayerRaw(new Layer("curves") { Adjustment = new CurvesAdjustment(Master: [new(0, 0), new(0.1f, 0.5f), new(1, 1)]) });
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            var gpu = g.ReadComposite16();
            var cpu = ReferenceCompositor.Composite16(doc);
            int worst = 0;
            for (int i = 0; i < cpu.Length; i++) worst = Math.Max(worst, Math.Abs(gpu[i] - cpu[i]));
            Assert.True(worst <= 64, $"GPU and CPU differ by {worst} of 65535");   // well under one 8-bit step (257)
            // A strong curve on dark values: at 8 bits this would collapse to a few levels; here they stay distinct.
            var reds = Enumerable.Range(0, 300).Select(x => gpu[x * 4]).Distinct().Count();
            Assert.True(reds > 250, $"only {reds} distinct levels survived");
            Assert.Contains(gpu, v => v % 257 != 0);
        }
    }

    [Fact]
    public void Projects_made_before_16_bit_still_open_exactly()
    {
        // A format-4 project: 8-bit BGRA tiles (chunk version 1), written by hand the way BadPIX used to.
        var bgra = new byte[Tile.Size * Tile.Size * 4];
        for (int i = 0; i < bgra.Length; i += 4) { bgra[i] = 10; bgra[i + 1] = 20; bgra[i + 2] = 200; bgra[i + 3] = 255; }
        var tiles = new MemoryStream();
        using (var w = new BinaryWriter(tiles, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("BPXT"u8.ToArray()); w.Write(1); w.Write(Tile.Size); w.Write(1);
            var z = new MemoryStream();
            using (var zs = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) zs.Write(bgra);
            w.Write(0); w.Write(0); w.Write((int)z.Length); w.Write(z.ToArray());
        }
        var zip = new MemoryStream();
        using (var a = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var s = a.CreateEntry("mimetype").Open()) s.Write("application/x-badpix"u8);
            using (var s = a.CreateEntry("document.json").Open())
                s.Write(Encoding.UTF8.GetBytes("""{ "format": "badpix", "version": 4, "width": 100, "height": 50, "depth": "u8", "tileSize": 256, "layers": [ { "type": "layer", "name": "old", "tiles": "tiles/a.bin" } ] }"""));
            using (var s = a.CreateEntry("tiles/a.bin").Open()) s.Write(tiles.ToArray());
        }
        var doc = ProjectFile.Read(new MemoryStream(zip.ToArray()));
        var p = Document.Pixel16(doc.Layers[0], 5, 5);
        Assert.Equal((Px.From8(200), Px.From8(20), Px.From8(10), Px.Max), p);
    }
}
