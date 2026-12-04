using BadPix.Core;
using BadPix.Gpu;
namespace BadPix.Tests;
/// <summary>Tom saw a paste land under the background, with the background gone from the canvas (devlog #10).</summary>
public class PasteTests
{
    [Fact]
    public void A_paste_lands_on_top_of_a_white_background_and_the_background_still_shows()
    {
        var doc = Document.CreateBlank(2560, 1440, (255, 255, 255));
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true)!;
        using var _ = dev;
        using var r = new CanvasRenderer(dev);
        using var g = new DocumentGpu(r, doc);
        g.ReadComposite();
        var px = new byte[1500 * 920 * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 10; px[i + 1] = 20; px[i + 2] = 30; px[i + 3] = 255; }
        var step = PixelOps.PasteAsLayer(doc, new ClipImage(530, 260, 1500, 920, px));
        doc.History.Push(step);
        g.SyncLayers();
        foreach (var t in step.Tiles) if (t.Target is { } ts) g.Upload(t.Layer, t.Key, ts.Get(t.Key), t.Mask);
        Assert.Equal("Background,Pasted", string.Join(",", doc.Layers.Select(l => l.Name)));
        var c = g.ReadComposite();
        Assert.Equal(255, c[3]);          // corner: white background, opaque
        Assert.Equal(255, c[0]);
    }
}
