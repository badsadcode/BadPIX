using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

/// <summary>
/// The GPU brush must produce the same pixels as the CPU reference (BadPix.Core.ReferenceStroke). Run on WARP (works
/// everywhere, CI included) and on the real GPU when there is one.
/// </summary>
public class GpuBrushTests
{
    public static TheoryData<bool> Devices => new() { true, false };

    private static List<(double X, double Y, float P)> Squiggle()
    {
        // Crosses tile edges (x = 256, 512; y = 256), changes pressure, doubles back over itself.
        var pts = new List<(double, double, float)>();
        for (int i = 0; i <= 200; i++)
        {
            double t = i / 200.0;
            pts.Add((40 + t * 520, 150 + Math.Sin(t * 9) * 130, (float)(0.2 + 0.8 * Math.Abs(Math.Sin(t * 5)))));
        }
        for (int i = 0; i <= 60; i++) pts.Add((560 - i * 6.3, 240 + i * 0.4, 0.9f));
        return pts;
    }

    private static Document Paint(Func<Document> make, BrushSettings brush, bool gpu, bool warp)
    {
        var doc = make();
        var builder = new StrokeBuilder(brush);
        var dabs = Squiggle().SelectMany(p => builder.Add(p.X, p.Y, p.P, hasPressure: true)).ToList();
        if (!gpu)
        {
            var reference = new ReferenceStroke(doc, brush);
            foreach (var d in dabs) reference.Apply(d);
            reference.Commit("stroke");
            return doc;
        }
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: warp) ?? throw new InvalidOperationException(reason);
        if (!warp && dev.IsSoftware) return Paint(make, brush, gpu: false, warp); // no real GPU here: nothing to compare
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, doc);
        g.BeginStroke(brush, doc.ActiveLayer);
        g.AddDabs(dabs);
        var (layer, _, tiles) = g.CommitStroke();
        foreach (var (k, px) in tiles) layer!.Tiles.Set(k, TileData.FromBytes(px));
        return doc;
    }

    private static void AssertClose(Document expected, Document actual, int tolerance)
    {
        var a = expected.ToBgra();
        var b = actual.ToBgra();
        int worst = 0, worstAt = -1, differing = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            if (d > 0) differing++;
            if (d > worst) { worst = d; worstAt = i; }
        }
        Assert.True(worst <= tolerance,
            $"GPU differs from the CPU reference by {worst} levels at pixel {worstAt / 4 % expected.Width},{worstAt / 4 / expected.Width} " +
            $"channel {worstAt % 4} ({differing} bytes differ)");
    }

    [Theory]
    [MemberData(nameof(Devices))]
    public void Soft_paint_stroke_matches_reference(bool warp)
    {
        var brush = new BrushSettings { Size = 40, Hardness = 0.3f, Flow = 0.4f, Opacity = 0.75f, Spacing = 0.08f, Color = (220, 30, 40) };
        Func<Document> make = () => Document.CreateBlank(600, 300, (250, 248, 240));
        AssertClose(Paint(make, brush, gpu: false, warp), Paint(make, brush, gpu: true, warp), tolerance: 1);
    }

    [Theory]
    [MemberData(nameof(Devices))]
    public void Hard_stroke_on_transparent_canvas_matches_reference(bool warp)
    {
        var brush = new BrushSettings { Size = 25, Hardness = 1f, Flow = 1f, Opacity = 1f, Color = (10, 120, 255) };
        Func<Document> make = () => Document.CreateBlank(600, 300, null);
        AssertClose(Paint(make, brush, gpu: false, warp), Paint(make, brush, gpu: true, warp), tolerance: 1);
    }

    [Theory]
    [MemberData(nameof(Devices))]
    public void Eraser_matches_reference(bool warp)
    {
        var brush = new BrushSettings { Size = 50, Hardness = 0.5f, Flow = 0.6f, Opacity = 0.9f, Mode = BrushMode.Erase };
        Func<Document> make = () => Document.CreateBlank(600, 300, (90, 160, 60));
        var cpu = Paint(make, brush, gpu: false, warp);
        AssertClose(cpu, Paint(make, brush, gpu: true, warp), tolerance: 1);
        // Stroke opacity 0.9 caps the eraser: however often it passes, 10 % stays (255 · 0.1 ≈ 26).
        Assert.Equal(26, cpu.PixelAt(560, 240).A);
    }

    [Fact]
    public void Stroke_never_paints_outside_the_canvas()
    {
        // 300 px wide: the second tile column is mostly outside the canvas. Paint across the edge.
        var doc = Document.CreateBlank(300, 100, null);
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, doc);
        g.BeginStroke(new BrushSettings { Size = 80, Color = (255, 0, 0) }, doc.ActiveLayer);
        g.AddDabs([new Dab(295, 50, 40, 1, 1)]);
        var tiles = g.CommitStroke().Tiles;
        var px = TileData.FromBytes(tiles[new TileKey(1, 0)]).Bgra();
        int outside = 0;
        for (int y = 0; y < Tile.Size; y++)
        for (int x = 300 - 256; x < Tile.Size; x++)
            if (px[y * Eight.Stride + x * 4 + 3] != 0) outside++;
        Assert.Equal(0, outside);
    }
}
