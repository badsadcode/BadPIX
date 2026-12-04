using BadPix.Core;
using BadPix.Gpu;
using BadPix.ProjectIO;

namespace BadPix.Tests;

/// <summary>Layers keep pixels moved off the canvas (Tom moved a layer half off and back, and half of it was gone).</summary>
public class OffCanvasTests
{
    private const int W = 400, H = 300;

    private static Document Doc()
    {
        var doc = new Document(W, H);
        doc.AddLayerRaw(new Layer("bg"));
        var l = new Layer("art");
        var px = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int i = (y * W + x) * 4;
            px[i] = (byte)(x * 3); px[i + 1] = (byte)(y * 5); px[i + 2] = (byte)((x ^ y) & 255); px[i + 3] = (byte)(x < 50 ? 0 : 255);
        }
        Document.LayerFromBgra(l.Tiles, W, H, px);
        doc.AddLayerRaw(l);
        doc.ActiveLayer = l;
        return doc;
    }

    [Fact]
    public void Moving_a_layer_off_the_canvas_and_back_loses_nothing()
    {
        var doc = Doc();
        var art = doc.ActiveLayer;
        var before = ReferenceCompositor.Composite(doc);
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(330, -170), "Move", false));
        Assert.Contains(art.Tiles.Tiles, t => t.Key.X >= doc.TilesX || t.Key.Y < 0);   // kept beyond the edge
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(-330, 170), "Move", false));
        Assert.Equal(before, ReferenceCompositor.Composite(doc));
    }

    [Fact]
    public void Pixels_beyond_the_reach_are_dropped()
    {
        var doc = Doc();
        var art = doc.ActiveLayer;
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(10_000, 0), "Move", false));
        Assert.Empty(art.Tiles.Tiles);
    }

    [Fact]
    public void Gpu_preview_shows_off_canvas_pixels_coming_back()
    {
        var doc = Doc();
        var art = doc.ActiveLayer;
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(-300, 120), "Move", false));
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            var back = Homography.Translation(300, -120);
            g.SetPreviewTransform([art], back);
            var seen = g.ReadComposite();
            doc.History.Push(TransformOps.Transform(doc, [art], back, "Move", false));
            var applied = ReferenceCompositor.Composite(doc);
            for (int i = 0; i < seen.Length; i++) Assert.InRange(seen[i] - applied[i], -1, 1);
        }
    }

    [Fact]
    public void Off_canvas_pixels_survive_save_and_load()
    {
        var doc = Doc();
        var art = doc.ActiveLayer;
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(-250, 0), "Move", false));
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(doc), ms);
        var back = ProjectFile.Read(new MemoryStream(ms.ToArray()));
        var art2 = back.AllLayers().First(l => l.Name == "art");
        TransformOps.Transform(back, [art2], Homography.Translation(250, 0), "Move", false);
        Assert.Equal(ReferenceCompositor.Composite(Doc()), ReferenceCompositor.Composite(back));
    }

    [Fact]
    public void Growing_the_canvas_reveals_them_and_cropping_drops_them()
    {
        var doc = Doc();
        var art = doc.ActiveLayer;
        doc.History.Push(TransformOps.Transform(doc, [art], Homography.Translation(200, 0), "Move", false));
        doc.History.Push(CanvasOps.CanvasSize(doc, W + 200, H, Anchor.Left)!);
        Assert.Equal(255, ReferenceCompositor.Pixel(doc, W + 150, 10).A);           // was beyond the old right edge
        doc.History.Push(CanvasOps.Crop(doc, 0, 0, 100, 100));
        Assert.DoesNotContain(art.Tiles.Tiles, t => !doc.Contains(t.Key));
    }

    [Fact]
    public void The_move_tool_picks_the_topmost_layer_you_can_see_there()
    {
        var doc = Doc();                                   // "art" is transparent left of x = 50
        var g = new Layer("group", isGroup: true);
        var dot = new Layer("dot");
        var px = new byte[W * H * 4];
        for (int y = 100; y < 120; y++) for (int x = 100; x < 120; x++) { int i = (y * W + x) * 4; px[i + 2] = 255; px[i + 3] = 255; }
        Document.LayerFromBgra(dot.Tiles, W, H, px);
        Document.AddChildRaw(g, dot);
        doc.AddLayerRaw(g);
        var hiddenTop = new Layer("hidden") { Visible = false };
        Document.LayerFromBgra(hiddenTop.Tiles, W, H, px);
        doc.AddLayerRaw(hiddenTop);

        Assert.Equal("dot", doc.LayerAt(110, 110)!.Name);         // inside a group, under a hidden layer
        Assert.Equal("art", doc.LayerAt(200, 200)!.Name);
        Assert.Null(doc.LayerAt(10, 10));                         // "bg" is empty, "art" transparent there
        dot.Opacity = 0;
        Assert.Equal("art", doc.LayerAt(110, 110)!.Name);         // invisible at 0 % opacity
        doc.History.Push(TransformOps.Transform(doc, [doc.AllLayers().First(l => l.Name == "art")], Homography.Translation(-W, 0), "Move", false));
        Assert.Equal("art", doc.LayerAt(-100, 10)!.Name);         // also beyond the canvas edge
    }

    /// <summary>Tom: crop, then Ctrl+Z, and BadPIX hit a bug ("Index was outside the bounds of the array").</summary>
    [Fact]
    public void Undoing_a_crop_with_a_gpu_copy_of_the_small_canvas_does_not_crash()
    {
        var doc = Doc();
        doc.History.Push(PixelOps.PasteAsLayer(doc, new ClipImage(-500, 0, 1400, 100, new byte[1400 * 100 * 4].Select((_, i) => (byte)(i % 4 == 3 ? 255 : 90)).ToArray())));
        doc.History.Push(CanvasOps.Crop(doc, 10, 10, 120, 90));
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))           // made for the cropped canvas
        {
            doc.History.Undo(new GpuTarget(doc, g));     // the old size comes back first, then its tiles
            Assert.Equal((W, H), (doc.Width, doc.Height));
        }
        using var dev2 = GpuDevice.TryCreate(out _, forceWarp: true)!;
        using var r2 = new CanvasRenderer(dev2);
        using var g2 = new DocumentGpu(r2, doc);          // what the app does next: a copy of the right size
        var seen = g2.ReadComposite();
        var want = ReferenceCompositor.Composite(doc);
        for (int i = 0; i < seen.Length; i++) Assert.InRange(seen[i] - want[i], -1, 1);
    }

    private sealed class GpuTarget(Document doc, DocumentGpu gpu) : IHistoryTarget
    {
        public void SetTile(Layer layer, TileKey key, TileData? tile, bool mask)
        {
            var set = mask ? layer.Mask!.Tiles : layer.Tiles;
            set.Set(key, tile);
            gpu.Upload(layer, key, set.Get(key), mask);
        }
        public void RestoreStack(LayerStackState state) => doc.RestoreStack(state);
    }
}
