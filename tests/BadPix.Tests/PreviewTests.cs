using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.Tests;

/// <summary>The navigator / histogram preview comes from the composite's mipmaps.</summary>
public class PreviewTests
{
    [Fact]
    public void The_preview_is_a_reduced_copy_of_the_composite()
    {
        var px = new byte[600 * 300 * 4];
        for (int y = 0; y < 300; y++)
        for (int x = 0; x < 600; x++)
        {
            int i = (y * 600 + x) * 4;
            if (x < 300) px[i + 2] = 255; else px[i] = 255;   // left red, right blue (BGRA)
            px[i + 3] = 255;
        }
        var doc = Document.FromBgra(600, 300, px);
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            var (prev, w, h) = g.ReadPreview(512);
            Assert.Equal((300, 150), (w, h));                       // one level down: fits 512
            int Left(int c) => prev[(75 * w + 40) * 4 + c];
            int Right(int c) => prev[(75 * w + 260) * 4 + c];
            Assert.Equal((0, 0, 255, 255), (Left(0), Left(1), Left(2), Left(3)));
            Assert.Equal((255, 0, 0, 255), (Right(0), Right(1), Right(2), Right(3)));
        }
    }
}
