using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

public class SelectionTests
{
    private static int Sum(Selection? s, int w, int h)
    {
        if (s == null) return 0;
        long t = 0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) t += s.ValueAt(x, y);
        return (int)Math.Round(t / 255.0);
    }

    [Fact]
    public void Rectangle_on_whole_pixels_selects_exactly_those_pixels()
    {
        var s = SelectionOps.Rectangle(600, 300, 250, 100, 270, 110);   // crosses the tile edge at x = 256
        Assert.Equal(255, s.ValueAt(250, 100));
        Assert.Equal(255, s.ValueAt(269, 109));
        Assert.Equal(0, s.ValueAt(270, 109));
        Assert.Equal(0, s.ValueAt(249, 100));
        Assert.Equal(20 * 10, Sum(s, 600, 300));
        Assert.Equal((250, 100, 269, 109), s.Bounds());
    }

    [Fact]
    public void Half_pixel_edges_are_half_selected()
    {
        var s = SelectionOps.Rectangle(100, 100, 10.5, 10, 20, 20);
        Assert.InRange(s.ValueAt(10, 15), 126, 129);
        Assert.Equal(255, s.ValueAt(11, 15));
    }

    [Fact]
    public void Ellipse_area_is_close_to_pi_r_squared_with_soft_edges()
    {
        var s = SelectionOps.Ellipse(400, 400, 100, 100, 300, 300);   // r = 100
        Assert.InRange(Sum(s, 400, 400), (int)(Math.PI * 10000 * 0.995), (int)(Math.PI * 10000 * 1.005));
        Assert.Equal(255, s.ValueAt(200, 200));
        Assert.Equal(0, s.ValueAt(105, 105));
        // somewhere on the edge there are partial values (anti-aliasing)
        Assert.Contains(Enumerable.Range(0, 400).Select(x => s.ValueAt(x, 200)), v => v is > 0 and < 255);
    }

    [Fact]
    public void Lasso_follows_even_odd_for_self_crossing_shapes()
    {
        // A bow-tie: two triangles meeting in the middle.
        var s = SelectionOps.Polygon(200, 100, [(0, 0), (200, 100), (200, 0), (0, 100)]);
        Assert.Equal(255, s.ValueAt(20, 50));
        Assert.Equal(255, s.ValueAt(180, 50));
        Assert.Equal(0, s.ValueAt(100, 10));
    }

    [Fact]
    public void Combine_modes_add_subtract_and_intersect()
    {
        var a = SelectionOps.Rectangle(100, 100, 0, 0, 60, 100);
        var b = SelectionOps.Rectangle(100, 100, 40, 0, 100, 100);
        Assert.Equal(100 * 100, Sum(Selection.Combine(a, b, SelectionMode.Add), 100, 100));
        Assert.Equal(40 * 100, Sum(Selection.Combine(a, b, SelectionMode.Subtract), 100, 100));
        Assert.Equal(20 * 100, Sum(Selection.Combine(a, b, SelectionMode.Intersect), 100, 100));
        Assert.Same(b, Selection.Combine(a, b, SelectionMode.Replace));
        Assert.Null(Selection.Combine(a, a, SelectionMode.Subtract));
        Assert.Equal(40 * 100, Sum(Selection.Invert(a, 100, 100), 100, 100));
    }

    [Fact]
    public void Magic_wand_fills_connected_similar_pixels_only_when_contiguous()
    {
        // Two red squares on white, not touching.
        var doc = Document.CreateBlank(300, 300, (255, 255, 255));
        var s = new ReferenceStroke(doc, new BrushSettings { Color = (255, 0, 0) });
        doc.Selection = SelectionOps.Rectangle(300, 300, 10, 10, 60, 60);
        PixelOps.Fill(doc, (250, 5, 5));
        doc.Selection = SelectionOps.Rectangle(300, 300, 200, 200, 280, 280);
        PixelOps.Fill(doc, (255, 0, 0));
        doc.Selection = null;
        var layer = doc.ActiveLayer;
        Func<int, int, (byte, byte, byte, byte)> px = (x, y) => Eight.PixelOf(layer, x, y);

        var connected = SelectionOps.MagicWand(300, 300, px, 30, 30, tolerance: 10, contiguous: true);
        Assert.Equal(50 * 50, Sum(connected, 300, 300));
        var everywhere = SelectionOps.MagicWand(300, 300, px, 30, 30, tolerance: 10, contiguous: false);
        Assert.Equal(50 * 50 + 80 * 80, Sum(everywhere, 300, 300));
        var strict = SelectionOps.MagicWand(300, 300, px, 30, 30, tolerance: 2, contiguous: false);
        Assert.Equal(50 * 50, Sum(strict, 300, 300));           // (250,5,5) vs (255,0,0) differ by 5
        var white = SelectionOps.MagicWand(300, 300, px, 150, 5, tolerance: 0, contiguous: true);
        Assert.Equal(300 * 300 - 50 * 50 - 80 * 80, Sum(white, 300, 300)); // around both squares, through the gaps
    }

    [Fact]
    public void Grow_shrink_and_feather()
    {
        var s = SelectionOps.Rectangle(200, 200, 50, 50, 150, 150);
        Assert.Equal(110 * 110, Sum(SelectionOps.GrowShrink(s, 5), 200, 200));
        Assert.Equal(90 * 90, Sum(SelectionOps.GrowShrink(s, -5), 200, 200));
        var f = SelectionOps.Feather(s, 10)!;
        Assert.InRange(Sum(f, 200, 200), 100 * 100 * 0.97, 100 * 100 * 1.03); // blurring keeps the area
        Assert.Equal(255, f.ValueAt(100, 100));
        Assert.InRange((int)f.ValueAt(50, 100), 90, 165);                     // the edge is about half
        Assert.InRange((int)f.ValueAt(44, 100), 1, 89);                       // soft outside
    }

    [Fact]
    public void Painting_stays_inside_the_selection_on_cpu_and_gpu_alike()
    {
        var brush = new BrushSettings { Size = 60, Hardness = 0.5f, Color = (0, 0, 255), Opacity = 0.9f };
        var dabs = new StrokeBuilder(brush);
        var all = Enumerable.Range(0, 100).SelectMany(i => dabs.Add(20 + i * 5.6, 150, 1, false)).ToList();
        var sel = SelectionOps.Ellipse(600, 300, 100, 50, 500, 250);
        sel = SelectionOps.Feather(sel, 6)!;

        var cpu = Document.CreateBlank(600, 300, (255, 255, 255));
        cpu.Selection = sel;
        var r = new ReferenceStroke(cpu, brush);
        foreach (var d in all) r.Apply(d);
        r.Commit("Brush");
        Assert.Equal(255, cpu.PixelAt(40, 150).R);   // outside the selection: untouched white
        Assert.Equal(26, cpu.PixelAt(300, 150).R);   // inside: painted at 90 % opacity (10 % of the white shows)

        var gpuDoc = Document.CreateBlank(600, 300, (255, 255, 255));
        gpuDoc.Selection = sel;
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var renderer = new CanvasRenderer(dev);
        using var g = new DocumentGpu(renderer, gpuDoc);
        g.SetSelection(sel);
        g.BeginStroke(brush, gpuDoc.ActiveLayer);
        g.AddDabs(all);
        var (layer, _, tiles) = g.CommitStroke();
        foreach (var (k, px) in tiles) layer!.Tiles.Set(k, TileData.FromBytes(px));
        var a = cpu.LayerToBgra(cpu.ActiveLayer);
        var b = gpuDoc.LayerToBgra(gpuDoc.ActiveLayer);
        int worst = 0;
        for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        Assert.True(worst <= 1, $"GPU differs by {worst}");
    }

    [Fact]
    public void Delete_fill_copy_and_paste_follow_the_selection()
    {
        var doc = Document.CreateBlank(300, 300, (0, 128, 255));
        doc.History.Push(LayerOps.Select(doc, SelectionOps.Rectangle(300, 300, 100, 100, 200, 150), "Rectangle")!);
        var clip = PixelOps.Copy(doc)!;
        Assert.Equal((100, 100, 100, 50), (clip.X, clip.Y, clip.Width, clip.Height));
        doc.History.Push(PixelOps.DeleteSelected(doc)!);
        Assert.Equal(0, doc.PixelAt(150, 120).A);
        Assert.Equal(255, doc.PixelAt(50, 50).A);
        doc.History.Push(PixelOps.PasteAsLayer(doc, clip));
        Assert.Equal(2, doc.Layers.Count);
        Assert.Equal((255, 128, 0, 255), doc.PixelAt(150, 120)); // pasted back in place (BGRA)
        doc.History.Push(PixelOps.Fill(doc, (255, 0, 0))!);      // fills the selection on the pasted layer
        Assert.Equal(255, doc.PixelAt(150, 120).R);
        doc.History.Push(LayerOps.Select(doc, null, "Deselect")!);
        Assert.Null(PixelOps.DeleteSelected(doc));               // nothing selected: delete refuses

        var target = new DocumentHistoryTarget(doc);
        doc.History.Undo(target);                                 // deselect is undoable
        Assert.NotNull(doc.Selection);
    }

    [Fact]
    public void Mask_from_selection_shows_exactly_the_selection()
    {
        var doc = Document.CreateBlank(512, 256, (255, 0, 0));
        doc.Selection = SelectionOps.Rectangle(512, 256, 300, 0, 512, 256);
        doc.History.Push(LayerOps.AddMask(doc)!);
        Assert.Equal(0, doc.PixelAt(100, 100).A);     // not selected: hidden, also in a tile with nothing selected
        Assert.Equal(255, doc.PixelAt(400, 100).A);
    }
}
