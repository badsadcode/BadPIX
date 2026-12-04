using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

/// <summary>Every built-in brush paints the same pixels on the GPU as the CPU reference, live and committed.</summary>
public class BrushLibraryTests
{
    public static TheoryData<string> Brushes()
    {
        var d = new TheoryData<string>();
        foreach (var b in BrushLibrary.All) d.Add(b.Name);
        return d;
    }

    private static BrushSettings Preset(string name) => BrushLibrary.All.First(b => b.Name == name) with { Color = (200, 60, 30) };

    /// <summary>An S-curve over tile edges with rising pressure.</summary>
    private static List<Dab> Dabs(BrushSettings brush)
    {
        var builder = new StrokeBuilder(brush, seed: 42);
        var dabs = new List<Dab>();
        for (int i = 0; i <= 160; i++)
        {
            double t = i / 160.0;
            dabs.AddRange(builder.Add(60 + t * 420, 150 + Math.Sin(t * 7) * 90, (float)(0.15 + 0.85 * t), hasPressure: true));
        }
        return dabs;
    }

    private static Document Canvas() => Document.CreateBlank(560, 300, (245, 240, 230));

    private static int Worst(byte[] a, byte[] b)
    {
        int w = 0;
        for (int i = 0; i < a.Length; i++) w = Math.Max(w, Math.Abs(a[i] - b[i]));
        return w;
    }

    [Theory]
    [MemberData(nameof(Brushes))]
    public void Gpu_paints_every_brush_like_the_reference(string name)
    {
        var brush = Preset(name);
        var dabs = Dabs(brush);

        var cpu = Canvas();
        var reference = new ReferenceStroke(cpu, brush);
        foreach (var d in dabs) reference.Apply(d);
        reference.Commit("stroke");
        var expected = cpu.ToBgra();

        var doc = Canvas();
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            g.BeginStroke(brush, doc.ActiveLayer);
            g.AddDabs(dabs);
            int live = Worst(expected, g.ReadComposite());          // what you see while still painting
            var (layer, _, tiles) = g.CommitStroke();
            foreach (var (k, px) in tiles) layer!.Tiles.Set(k, TileData.FromBytes(px));
            int committed = Worst(expected, doc.ToBgra());
            Assert.True(live <= 1, $"{name}: the live stroke differs from the reference by {live}");
            Assert.True(committed <= 1, $"{name}: the committed stroke differs by {committed}");
            Assert.NotEqual(Canvas().ToBgra(), expected);                // it painted something
        }
    }

    [Fact]
    public void The_same_stroke_gives_the_same_dabs_and_a_new_seed_different_ones()
    {
        var splatter = Preset("Splatter");
        Assert.Equal(Dabs(splatter), Dabs(splatter));
        var other = new StrokeBuilder(splatter, seed: 7);
        var b = new List<Dab>();
        for (int i = 0; i <= 160; i++) { double t = i / 160.0; b.AddRange(other.Add(60 + t * 420, 150 + Math.Sin(t * 7) * 90, (float)(0.15 + 0.85 * t), true)); }
        Assert.NotEqual(Dabs(splatter), b);
    }

    [Fact]
    public void Tips_and_grains_are_well_formed()
    {
        foreach (var id in BrushTip.BuiltIn.Where(i => i != "round"))
        {
            var tip = BrushTip.Get(id)!;
            Assert.Single(tip.Levels[^1]);
            Assert.All(Enumerable.Range(0, tip.Size), i => Assert.Equal(0, tip.Levels[0][i]));   // empty edge row
            Assert.True(tip.Levels[0].Max() > 0.5f, $"{id} is nearly empty");
            Assert.Equal(0, tip.Sample(0, 0.5f, 0));
        }
        foreach (var id in Grain.BuiltIn)
        {
            var g = Grain.Get(id)!;
            // Tiles seamlessly: crossing from the last column into the first jumps no more than any step inside does
            // (the canvas weave jumps at every thread crossing on purpose; the tile edge must just be one more).
            float seam = 0, inside = 0;
            for (int y = 0; y < Grain.Size; y++)
            {
                seam = MathF.Max(seam, MathF.Abs(g.Values[y * Grain.Size + Grain.Size - 1] - g.Values[y * Grain.Size]));
                for (int x = 0; x < Grain.Size - 1; x++)
                    inside = MathF.Max(inside, MathF.Abs(g.Values[y * Grain.Size + x + 1] - g.Values[y * Grain.Size + x]));
            }
            Assert.True(seam <= inside + 1e-4f, $"{id} has a visible seam ({seam} at the edge, at most {inside} inside)");
        }
        Assert.Null(BrushTip.Get("round"));
    }

    [Fact]
    public void Picking_a_preset_keeps_the_colour_and_mode()
    {
        var mine = new BrushSettings { Color = (1, 2, 3), Mode = BrushMode.Erase, Size = 5 };
        var charcoal = BrushLibrary.Apply(mine, Preset("Charcoal"));
        Assert.Equal((byte)1, charcoal.Color.R);
        Assert.Equal(BrushMode.Erase, charcoal.Mode);
        Assert.Equal("chalk", charcoal.Tip);
        Assert.Equal(36, charcoal.Size);
    }
}
