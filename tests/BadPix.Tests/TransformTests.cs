using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

public class TransformTests
{
    private static Document Sample(int w = 400, int h = 300)
    {
        var doc = Document.CreateBlank(w, h, (255, 255, 255));
        var top = new Layer("art");
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            bool inside = x > 100 && x < 300 && y > 80 && y < 220;
            px[i] = (byte)(x * 3); px[i + 1] = (byte)(y * 2); px[i + 2] = (byte)((x ^ y) & 255); px[i + 3] = inside ? (byte)(128 + (x % 2) * 127) : (byte)0;
        }
        Document.LayerFromBgra(top.Tiles, w, h, px);
        doc.AddLayerRaw(top);
        doc.ActiveLayer = top;
        return doc;
    }

    /// <summary>Every layer's pixels, with the colour of fully transparent pixels zeroed (it's invisible and not kept).</summary>
    private static byte[] Snapshot(Document d)
    {
        var all = d.AllLayers().Where(l => !l.IsGroup).SelectMany(l => d.LayerToBgra(l)).ToArray();
        for (int i = 0; i < all.Length; i += 4) if (all[i + 3] == 0) all[i] = all[i + 1] = all[i + 2] = 0;
        return all;
    }

    [Fact]
    public void Homography_maps_rectangle_corners_to_the_quad_and_inverts()
    {
        var q = new (double, double)[] { (10, 20), (210, 0), (230, 190), (0, 150) };
        var h = Homography.RectToQuad((50, 50, 150, 100), q);
        var (x, y) = h.Apply(150, 100);
        Assert.Equal(230, x, 6);
        Assert.Equal(190, y, 6);
        var back = h.Inverse().Apply(x, y);
        Assert.Equal(150, back.X, 6);
        Assert.Equal(100, back.Y, 6);
    }

    [Theory]
    [InlineData("rotate")]
    [InlineData("perspective")]
    public void Gpu_preview_matches_the_applied_transform(string kind)
    {
        var h = kind == "rotate"
            ? Homography.Similar(1.3, 0.8, 0.4, 200, 150, 15, -10)
            : Homography.RectToQuad((101, 81, 300, 220), [(80, 60), (330, 100), (300, 250), (120, 200)]);

        var preview = Sample();
        using var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using var r = new CanvasRenderer(dev);
        using var g = new DocumentGpu(r, preview);
        g.SetPreviewTransform([preview.ActiveLayer], h);
        var seen = g.ReadComposite();

        var applied = Sample();
        applied.History.Push(TransformOps.Transform(applied, [applied.ActiveLayer], h, "Free transform", false));
        var result = ReferenceCompositor.Composite(applied);

        int worst = 0, at = 0;
        for (int i = 0; i < seen.Length; i++) { int d = Math.Abs(seen[i] - result[i]); if (d > worst) { worst = d; at = i; } }
        Assert.True(worst <= 2, $"{kind}: preview differs from the result by {worst} at {at / 4 % 400},{at / 4 / 400}");
    }

    [Fact]
    public void Integer_moves_are_exact_and_undo_exactly()
    {
        var doc = Sample();
        var before = Snapshot(doc);
        var px = Eight.PixelOf(doc.ActiveLayer, 150, 100);
        doc.History.Push(TransformOps.Transform(doc, [doc.ActiveLayer], Homography.Translation(37, -21), "Move", false));
        Assert.Equal(px, Eight.PixelOf(doc.ActiveLayer, 187, 79));
        doc.History.Undo(new DocumentHistoryTarget(doc));
        Assert.Equal(before, Snapshot(doc));
    }

    [Fact]
    public void Moving_selected_pixels_lifts_them_and_drops_them_in_one_step()
    {
        var doc = Document.CreateBlank(300, 200, (0, 0, 255));
        doc.Selection = SelectionOps.Rectangle(300, 200, 10, 10, 60, 60);
        var before = Snapshot(doc);
        var f = TransformOps.Lift(doc, doc.ActiveLayer)!;
        Assert.Equal(2, doc.Layers.Count);                       // the temporary floating layer
        doc.History.Push(TransformOps.Drop(doc, f, Homography.Translation(100, 50), "Move selection"));
        Assert.Single(doc.Layers);
        Assert.Equal(0, doc.PixelAt(30, 30).A);                   // a hole where the pixels were
        Assert.Equal((255, 255), (doc.PixelAt(130, 80).B, doc.PixelAt(130, 80).A)); // and the (blue) pixels here now
        Assert.Equal(255, doc.Selection!.ValueAt(130, 80));       // the selection moved along
        doc.History.Undo(new DocumentHistoryTarget(doc));
        Assert.Equal(before, Snapshot(doc));
        Assert.Equal(255, doc.Selection!.ValueAt(30, 30));
    }

    [Fact]
    public void Cancelling_a_lift_puts_everything_back()
    {
        var doc = Document.CreateBlank(300, 200, (0, 0, 255));
        doc.Selection = SelectionOps.Ellipse(300, 200, 10, 10, 160, 120);
        var before = Snapshot(doc);
        var f = TransformOps.Lift(doc, doc.ActiveLayer)!;
        TransformOps.Cancel(doc, f);
        Assert.Single(doc.Layers);
        Assert.Equal(before, Snapshot(doc));
        Assert.False(doc.History.CanUndo);
    }

    [Fact]
    public void Crop_and_canvas_size_change_the_size_and_undo_restores_it()
    {
        var doc = Sample();
        doc.ActiveLayer.Mask = new LayerMask();
        doc.Selection = SelectionOps.Rectangle(400, 300, 120, 90, 200, 150);
        var before = Snapshot(doc);
        var px = Eight.PixelOf(doc.ActiveLayer, 150, 100);

        doc.History.Push(CanvasOps.Crop(doc, 100, 50, 260, 200));
        Assert.Equal((260, 200), (doc.Width, doc.Height));
        Assert.Equal(px, Eight.PixelOf(doc.ActiveLayer, 50, 50));
        Assert.Equal(255, doc.Selection!.ValueAt(20, 40));

        doc.History.Push(CanvasOps.CanvasSize(doc, 300, 300, Anchor.BottomRight)!);
        Assert.Equal((300, 300), (doc.Width, doc.Height));
        Assert.Equal(px, Eight.PixelOf(doc.ActiveLayer, 90, 150));
        Assert.Equal(0, doc.PixelAt(5, 5).A);                     // new room is transparent

        var target = new DocumentHistoryTarget(doc);
        doc.History.Undo(target);
        doc.History.Undo(target);
        Assert.Equal((400, 300), (doc.Width, doc.Height));
        Assert.Equal(before, Snapshot(doc));
        Assert.Equal(255, doc.Selection!.ValueAt(150, 100));
    }

    [Fact]
    public void Rotating_the_canvas_four_times_is_the_identity()
    {
        var doc = Sample();
        var before = Snapshot(doc);
        var px = Eight.PixelOf(doc.ActiveLayer, 150, 100);
        doc.History.Push(CanvasOps.Turn(doc, CanvasTurn.Rotate90Right));
        Assert.Equal((300, 400), (doc.Width, doc.Height));
        Assert.Equal(px, Eight.PixelOf(doc.ActiveLayer, 300 - 1 - 100, 150));
        for (int i = 0; i < 3; i++) doc.History.Push(CanvasOps.Turn(doc, CanvasTurn.Rotate90Right));
        Assert.Equal(before, Snapshot(doc));
        doc.History.Push(CanvasOps.Turn(doc, CanvasTurn.FlipHorizontal));
        Assert.Equal(px, Eight.PixelOf(doc.ActiveLayer, 400 - 1 - 150, 100));
    }

    [Fact]
    public void Image_size_scales_everything_and_keeps_flat_colours()
    {
        var doc = Document.CreateBlank(400, 300, (10, 200, 30));
        doc.Selection = SelectionOps.Rectangle(400, 300, 0, 0, 200, 300);
        doc.History.Push(CanvasOps.ImageSize(doc, 200, 150)!);
        Assert.Equal((200, 150), (doc.Width, doc.Height));
        Assert.Equal((30, 200, 10, 255), doc.PixelAt(100, 75));   // a flat colour stays exactly that colour
        Assert.Equal(255, doc.Selection!.ValueAt(50, 75));
        Assert.Equal(0, doc.Selection!.ValueAt(150, 75));
        doc.History.Push(CanvasOps.ImageSize(doc, 800, 600)!);
        Assert.Equal((30, 200, 10, 255), doc.PixelAt(799, 599));
    }

    [Fact]
    public void Resize_halving_averages_neighbouring_pixels()
    {
        // A 32×1 strip of alternating black and white → 16×1: mid grey away from the ends (no aliasing into stripes).
        var src = new byte[32 * 4];
        for (int i = 0; i < 32; i++) { byte v = (byte)(i % 2 == 0 ? 0 : 255); src[i * 4] = src[i * 4 + 1] = src[i * 4 + 2] = v; src[i * 4 + 3] = 255; }
        var dst = ReferenceCompositor.ToBgra8(Resample.Resize(src.Select(v => Px.From8(v)).ToArray(), 32, 1, 16, 1));   // channel order doesn't matter here
        for (int o = 1; o < 15; o++) Assert.InRange(dst[o * 4], 124, 131);
    }
}
