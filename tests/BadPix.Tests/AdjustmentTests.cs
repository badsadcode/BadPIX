using BadPix.Core;
using BadPix.Gpu;
using BadPix.ProjectIO;

namespace BadPix.Tests;

public class AdjustmentTests
{
    private const int S = 300;

    private static byte[] Pattern(int seed, bool alphaRamp)
    {
        var px = new byte[S * S * 4];
        for (int y = 0; y < S; y++)
        for (int x = 0; x < S; x++)
        {
            int i = (y * S + x) * 4;
            px[i] = (byte)((x * 3 + seed * 40) & 255);
            px[i + 1] = (byte)((y * 2 + seed * 90) & 255);
            px[i + 2] = (byte)(((x ^ y) + seed * 17) & 255);
            px[i + 3] = alphaRamp ? (byte)((x + y + seed * 30) % 256) : (byte)255;
        }
        return px;
    }

    private static Layer Raster(string name, int seed, bool ramp)
    {
        var l = new Layer(name);
        Document.LayerFromBgra(l.Tiles, S, S, Pattern(seed, ramp));
        return l;
    }

    private static LayerMask Ramp()
    {
        var m = new LayerMask();
        var px = new byte[S * S * 4];
        for (int y = 0; y < S; y++)
        for (int x = 0; x < S; x++)
        {
            int i = (y * S + x) * 4;
            px[i] = px[i + 1] = px[i + 2] = (byte)(y * 255 / (S - 1)); px[i + 3] = 255;
        }
        Document.LayerFromBgra(m.Tiles, S, S, px);
        return m;
    }

    public static IEnumerable<object[]> Every() => Adjustment.Defaults.Select(a => new object[] { a.Title });

    /// <summary>Each adjustment with settings that really change something.</summary>
    private static Adjustment Strong(string title) => title switch
    {
        "Levels" => new LevelsAdjustment(0.1f, 0.85f, 1.6f, 0.05f, 0.95f),
        "Curves" => new CurvesAdjustment(
            Master: [new(0, 0), new(0.25f, 0.15f), new(0.75f, 0.9f), new(1, 1)],
            Red: [new(0, 0.1f), new(1, 0.9f)], Blue: [new(0, 0), new(0.5f, 0.6f), new(1, 1)]),
        "Hue / Saturation" => new HueSaturationAdjustment(75, 0.4f, -0.2f),
        "Exposure" => new ExposureAdjustment(1.3f, -0.02f, 1.2f),
        "Colour balance" => new ColorBalanceAdjustment(0.5f, -0.3f, 0.2f, -0.4f, 0.6f, 0.1f, 0.3f, 0.2f, -0.7f),
        "Brightness / Contrast" => new BrightnessContrastAdjustment(0.3f, 0.4f),
        "Invert" => new InvertAdjustment(),
        _ => throw new ArgumentException(title),
    };

    /// <summary>
    /// Background; a group holding a half-transparent layer and an adjustment (so it only reaches the group); the
    /// adjustment under test on top with a mask, a blend mode and 80 % opacity.
    /// </summary>
    private static Document Tree(Adjustment top, BlendMode blend = BlendMode.Normal)
    {
        var doc = new Document(S, S);
        doc.AddLayerRaw(Raster("bg", 1, false));
        var g = new Layer("group", isGroup: true) { Blend = BlendMode.Normal };
        Document.AddChildRaw(g, Raster("inside", 2, true));
        Document.AddChildRaw(g, new Layer("invert inside") { Adjustment = new InvertAdjustment(), Opacity = 0.5f });
        doc.AddLayerRaw(g);
        doc.AddLayerRaw(new Layer("adjust") { Adjustment = top, Mask = Ramp(), Opacity = 0.8f, Blend = blend });
        return doc;
    }

    private static void AssertClose(byte[] expected, byte[] actual, string what, int tolerance = 1)
    {
        int worst = 0, at = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            if (d > worst) { worst = d; at = i; }
        }
        Assert.True(worst <= tolerance, $"{what}: differs by {worst} at pixel {at / 4 % S},{at / 4 / S} channel {at % 4}");
    }

    [Theory]
    [MemberData(nameof(Every))]
    public void Gpu_runs_every_adjustment_like_the_reference(string title)
    {
        var doc = Tree(Strong(title));
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            AssertClose(ReferenceCompositor.Composite(doc), g.ReadComposite(), title);
            doc.Layers[2].Blend = BlendMode.Overlay;   // and with a blend mode
            g.SyncLayers();
            AssertClose(ReferenceCompositor.Composite(doc), g.ReadComposite(), title + " (overlay)");
        }
    }

    [Theory]
    [MemberData(nameof(Every))]
    public void Default_settings_change_nothing_except_invert(string title)
    {
        var a = Adjustment.Defaults.First(d => d.Title == title);
        for (int i = 0; i <= 255; i += 5)
        {
            float v = i / 255f;
            var (r, g, b) = AdjustmentMath.Apply(a, v, 1 - v, 0.5f);
            if (a is InvertAdjustment) { Assert.Equal(1 - v, r, 3); continue; }
            Assert.True(Math.Abs(r - v) < 0.6f / 255 && Math.Abs(g - (1 - v)) < 0.6f / 255 && Math.Abs(b - 0.5f) < 0.6f / 255, $"{title} moved {v}");
        }
    }

    [Fact]
    public void Adjustments_never_change_transparency_and_skip_empty_pixels()
    {
        var a = new InvertAdjustment();
        Assert.Equal((0f, 0f, 0f, 0f), AdjustmentMath.Composite((0, 0, 0, 0), a, BlendMode.Normal, 1));
        var o = AdjustmentMath.Composite((0.2f, 0.4f, 0.6f, 0.3f), a, BlendMode.Normal, 1);
        Assert.Equal(0.3f, o.A);
        Assert.Equal(0.8f, o.R, 4);
    }

    [Fact]
    public void Some_known_values()
    {
        // Levels: input white at 0.5 doubles; gamma 2 lifts the midtones (0.25 → 0.5).
        Assert.Equal(0.8f, AdjustmentMath.Levels(new LevelsAdjustment(InWhite: 0.5f), 0.4f), 4);
        Assert.Equal(0.5f, AdjustmentMath.Levels(new LevelsAdjustment(Gamma: 2), 0.25f), 4);
        // Exposure: +1 stop doubles the light (in linear light).
        float v = AdjustmentMath.Exposure(new ExposureAdjustment(1), 0.5f);
        Assert.Equal(2 * AdjustmentMath.SrgbToLinear(0.5f), AdjustmentMath.SrgbToLinear(v), 4);
        // Hue: +120° turns red into green; saturation −1 makes grey.
        var (r, g, b) = AdjustmentMath.HueSat(new HueSaturationAdjustment(120), 1, 0, 0);
        Assert.Equal((0f, 1f, 0f), (MathF.Round(r, 3), MathF.Round(g, 3), MathF.Round(b, 3)));
        var grey = AdjustmentMath.HueSat(new HueSaturationAdjustment(Saturation: -1), 0.9f, 0.3f, 0.1f);
        Assert.Equal(grey.R, grey.G, 4);
        // Curves go through their points and don't overshoot.
        var f = AdjustmentMath.Spline([new(0, 0), new(0.3f, 0.6f), new(0.6f, 0.62f), new(1, 1)]);
        Assert.Equal(0.6f, f(0.3f), 4);
        for (float x = 0.3f; x <= 0.6f; x += 0.01f) Assert.InRange(f(x), 0.6f - 1e-4f, 0.62f + 1e-4f);
        // Colour balance: red highlights push a bright red channel up, leave shadows alone.
        Assert.True(AdjustmentMath.Balance(0.9f, 0, 0, 1) > 0.9f);
        Assert.Equal(0.05f, AdjustmentMath.Balance(0.05f, 0, 0, 1), 4);
    }

    [Fact]
    public void Adding_editing_and_undoing_an_adjustment_layer()
    {
        var doc = Document.CreateBlank(S, S, (200, 100, 50));
        var plain = ReferenceCompositor.Composite(doc);
        var add = LayerOps.AddAdjustment(doc, new InvertAdjustment());
        doc.History.Push(add);
        var adj = doc.ActiveLayer;
        Assert.True(adj.IsAdjustment);
        Assert.True(doc.EditMask);                                 // the brush paints its mask
        Assert.Equal("Invert 1", adj.Name);
        Assert.Equal((205, 155, 55, 255), Px(doc));                 // B G R A of (200, 100, 50) inverted

        doc.History.Push(LayerOps.SetAdjustment(doc, adj, new LevelsAdjustment(OutWhite: 0.5f))!);
        doc.History.Push(LayerOps.SetAdjustment(doc, adj, new LevelsAdjustment(OutWhite: 0.25f))!); // a slider drag: one step
        Assert.Equal(50, Px(doc).R);                                 // 200 × 0.25
        var target = new Target(doc);
        doc.History.Undo(target);
        Assert.IsType<InvertAdjustment>(adj.Adjustment);           // back past the whole drag
        doc.History.Undo(target);
        Assert.Equal(plain, ReferenceCompositor.Composite(doc));
        Assert.Null(LayerOps.SetAdjustment(doc, doc.ActiveLayer, new InvertAdjustment())); // not an adjustment layer
    }

    private static (int B, int G, int R, int A) Px(Document doc)
    {
        var p = ReferenceCompositor.Pixel(doc, 10, 10);
        return (p.B, p.G, p.R, p.A);
    }

    private sealed class Target(Document doc) : IHistoryTarget
    {
        public void SetTile(Layer layer, TileKey key, TileData? tile, bool mask) => (mask ? layer.Mask!.Tiles : layer.Tiles).Set(key, tile);
        public void RestoreStack(LayerStackState state) => doc.RestoreStack(state);
    }

    [Fact]
    public void Merging_an_adjustment_down_burns_it_into_the_layer_and_keeps_the_picture()
    {
        var doc = new Document(S, S);
        doc.AddLayerRaw(Raster("bg", 1, false));
        doc.AddLayerRaw(Raster("paint", 3, true));
        doc.AddLayerRaw(new Layer("curves") { Adjustment = Strong("Curves"), Mask = Ramp(), Opacity = 0.7f });
        doc.ActiveLayer = doc.Layers[2];
        var before = ReferenceCompositor.Composite(doc);
        Assert.True(LayerOps.CanMergeDown(doc, out _));
        doc.History.Push(LayerOps.MergeDown(doc)!);
        Assert.Equal(2, doc.Layers.Count);
        // The adjustment now only reaches "paint" (not the background through its transparent parts): compare where
        // "paint" is fully opaque, i.e. nothing of the background shows.
        var after = ReferenceCompositor.Composite(doc);
        for (int i = 0; i < after.Length; i += 4)
        {
            int x = i / 4 % S, y = i / 4 / S;
            if ((x + y + 90) % 256 != 255) continue;
            for (int c = 0; c < 3; c++) Assert.InRange(after[i + c] - before[i + c], -1, 1);
        }
        // Nothing to merge into below an adjustment layer.
        doc.History.Push(LayerOps.AddAdjustment(doc, new InvertAdjustment()));
        doc.History.Push(LayerOps.AddAdjustment(doc, new InvertAdjustment()));
        Assert.False(LayerOps.CanMergeDown(doc, out var why));
        Assert.Contains("adjustment", why);
    }

    [Fact]
    public void Adjustment_layers_survive_save_and_load()
    {
        var doc = Tree(Strong("Curves"));
        doc.Layers[1].Children[1].Adjustment = Strong("Hue / Saturation");
        foreach (var a in Adjustment.Defaults.Select(d => Strong(d.Title)))
            doc.AddLayerRaw(new Layer(a.Title) { Adjustment = a, Visible = false });
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(doc), ms);
        var back = ProjectFile.Read(new MemoryStream(ms.ToArray()));
        var a1 = doc.AllLayers().ToList();
        var a2 = back.AllLayers().ToList();
        Assert.Equal(a1.Count, a2.Count);
        for (int i = 0; i < a1.Count; i++)
        {
            Assert.Equal(a1[i].Adjustment?.GetType(), a2[i].Adjustment?.GetType());
            if (a1[i].Adjustment is CurvesAdjustment c1)
            {
                var c2 = (CurvesAdjustment)a2[i].Adjustment!;
                Assert.Equal(c1.Master, c2.Master);
                Assert.Equal(c1.Red, c2.Red);
                Assert.Null(c2.Green);
            }
            else Assert.Equal(a1[i].Adjustment, a2[i].Adjustment);   // records: equal settings
        }
        Assert.Equal(ReferenceCompositor.Composite(doc), ReferenceCompositor.Composite(back));
    }
}
