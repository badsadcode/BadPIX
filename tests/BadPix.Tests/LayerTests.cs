using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

public class LayerTests
{
    /// <summary>Colourful, partly transparent test pixels: gradients plus an alpha ramp, different per seed.</summary>
    private static byte[] Pattern(int w, int h, int seed, bool alphaRamp)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            px[i] = (byte)((x * 3 + seed * 40) & 255);
            px[i + 1] = (byte)((y * 2 + seed * 90) & 255);
            px[i + 2] = (byte)(((x ^ y) + seed * 17) & 255);
            px[i + 3] = alphaRamp ? (byte)((x + y + seed * 30) % 256) : (byte)255;
        }
        return px;
    }

    private static Document ThreeLayers(BlendMode mode)
    {
        // 300×300: four tiles, the right/bottom ones partly outside the canvas.
        var doc = Document.CreateBlank(300, 300, null);
        Document.LayerFromBgra(doc.ActiveLayer.Tiles, 300, 300, Pattern(300, 300, 1, alphaRamp: false));
        doc.History.Push(LayerOps.AddFromPixels(doc, "middle", Pattern(300, 300, 2, alphaRamp: true)));
        doc.ActiveLayer.Blend = mode;
        doc.ActiveLayer.Opacity = 0.8f;
        doc.History.Push(LayerOps.AddFromPixels(doc, "top", Pattern(300, 300, 3, alphaRamp: true)));
        doc.ActiveLayer.Blend = mode;
        doc.ActiveLayer.Opacity = 0.6f;
        return doc;
    }

    public static TheoryData<BlendMode> Modes() { var d = new TheoryData<BlendMode>(); foreach (var m in BlendMath.All) d.Add(m); return d; }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Gpu_composite_matches_reference_for_every_blend_mode(BlendMode mode)
    {
        var doc = ThreeLayers(mode);
        var expected = ReferenceCompositor.Composite(doc);
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, doc);
        var actual = g.ReadComposite();
        int worst = 0, at = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            if (d > worst) { worst = d; at = i; }
        }
        Assert.True(worst <= 1, $"{mode}: GPU differs by {worst} at pixel {at / 4 % 300},{at / 4 / 300} channel {at % 4}");
    }

    [Fact]
    public void Hidden_layers_and_opacity_are_respected_and_the_gpu_follows_changes()
    {
        var doc = ThreeLayers(BlendMode.Normal);
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, doc);
        g.ReadComposite();
        doc.History.Push(LayerOps.SetProperties(doc, doc.Layers[2], "Hide", l => l.Visible = false)!);
        doc.History.Push(LayerOps.SetProperties(doc, doc.Layers[1], "Opacity", l => l.Opacity = 0.25f)!);
        g.SyncLayers();
        AssertClose(ReferenceCompositor.Composite(doc), g.ReadComposite());
    }

    [Fact]
    public void Painting_targets_the_active_layer_only()
    {
        var doc = ThreeLayers(BlendMode.Normal);
        var bottom = doc.Layers[0];
        var bottomTile = bottom.Tiles.Get(new TileKey(0, 0));
        doc.ActiveLayer = doc.Layers[1];
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, doc);
        g.BeginStroke(new BrushSettings { Size = 30, Color = (255, 0, 0) }, doc.ActiveLayer);
        g.AddDabs([new Dab(100, 100, 15, 1, 1)]);
        var (layer, _, tiles) = g.CommitStroke();
        Assert.Same(doc.Layers[1], layer);
        foreach (var (k, px) in tiles) layer!.Tiles.Set(k, TileData.FromBytes(px));
        Assert.Same(bottomTile, bottom.Tiles.Get(new TileKey(0, 0)));
        Assert.Equal(255, Eight.PixelOf(doc.Layers[1], 100, 100).R);
        AssertClose(ReferenceCompositor.Composite(doc), g.ReadComposite());
    }

    [Fact]
    public void Alpha_lock_recolours_but_keeps_transparency()
    {
        var doc = Document.CreateBlank(256, 256, null);
        doc.ActiveLayer.Tiles.Set(new TileKey(0, 0), Eight.Solid(0, 255, 0, 128));
        doc.ActiveLayer.LockAlpha = true;
        var s = new ReferenceStroke(doc, new BrushSettings { Size = 40, Color = (255, 0, 0), Hardness = 1 });
        s.Apply(new Dab(50, 50, 20, 1, 1));
        s.Commit("Brush");
        var (b, g, r, a) = Eight.PixelOf(doc.ActiveLayer, 50, 50);
        Assert.Equal((0, 0, 255, 128), (b, g, r, a)); // red now, still half transparent
    }

    [Fact]
    public void Layer_operations_undo_and_redo_exactly()
    {
        var doc = Document.CreateBlank(512, 256, (255, 255, 255));
        var target = new DocumentHistoryTarget(doc);
        var bg = doc.ActiveLayer;
        doc.History.Push(LayerOps.Add(doc));
        var paint = doc.ActiveLayer;
        var s = new ReferenceStroke(doc, new BrushSettings { Size = 20, Color = (0, 0, 255) });
        s.Apply(new Dab(300, 100, 10, 1, 1));
        doc.History.Push(s.Commit("Brush"));
        doc.History.Push(LayerOps.Duplicate(doc));
        var copy = doc.ActiveLayer;
        Assert.Same(paint.Tiles.Get(new TileKey(1, 0)), copy.Tiles.Get(new TileKey(1, 0))); // duplicate shares tiles
        doc.History.Push(LayerOps.Move(doc, -1)!);
        Assert.Equal([bg, copy, paint], doc.Layers);
        doc.History.Push(LayerOps.Delete(doc)!);
        Assert.Equal([bg, paint], doc.Layers);
        Assert.Same(bg, doc.ActiveLayer);  // after deleting, the layer below becomes active
        doc.ActiveLayer = paint;
        doc.History.Push(LayerOps.MergeDown(doc)!);
        Assert.Equal([bg], doc.Layers);
        Assert.Equal(255, doc.PixelAt(300, 100).B);
        long merged = doc.History.Revision;

        // all the way back
        while (doc.History.CanUndo) doc.History.Undo(target);
        Assert.Equal([bg], doc.Layers);
        Assert.Equal(255, doc.PixelAt(300, 100).R); // white again: nothing painted
        Assert.Equal(0, doc.History.Revision);

        // and forward again
        while (doc.History.CanRedo) doc.History.Redo(target);
        Assert.Equal([bg], doc.Layers);
        Assert.Equal(255, doc.PixelAt(300, 100).B);
        Assert.Equal(merged, doc.History.Revision); // same state, same revision: "unsaved changes" stays exact
    }

    [Fact]
    public void Slider_drags_merge_into_one_undo_step()
    {
        var doc = Document.CreateBlank(64, 64, (0, 0, 0));
        var l = doc.ActiveLayer;
        for (int i = 1; i <= 10; i++)
            doc.History.Push(LayerOps.SetProperties(doc, l, "Layer opacity", x => x.Opacity = 1 - i * 0.05f, mergeKey: "opacity")!);
        Assert.Equal(1, doc.History.UndoCount);
        doc.History.Undo(new DocumentHistoryTarget(doc));
        Assert.Equal(1f, l.Opacity);
    }

    [Fact]
    public void The_last_layer_cannot_be_deleted_and_hidden_layers_do_not_merge()
    {
        var doc = Document.CreateBlank(64, 64, (0, 0, 0));
        Assert.Null(LayerOps.Delete(doc));
        doc.History.Push(LayerOps.Add(doc));
        doc.ActiveLayer.Visible = false;
        Assert.Null(LayerOps.MergeDown(doc));
    }

    /// <summary>GPU and CPU round at 16 bits before 8, so a value on an 8-bit rounding boundary may land either way.</summary>
    private static void AssertClose(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Assert.InRange(actual[i] - expected[i], -1, 1);
    }
}
