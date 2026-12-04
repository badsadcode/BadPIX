using BadPix.Core;
using BadPix.Gpu;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BadPix.Tests;

/// <summary>The display pass converts the picture's colours to the monitor's, like the CPU reference.</summary>
public class DisplayColorTests
{
    private const int W = 64, H = 16;

    private static byte[] Render(Document doc, ColorTransform? color)
    {
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        using (dev)
        using (var r = new CanvasRenderer(dev))
        using (var g = new DocumentGpu(r, doc))
        {
            var d = dev.Device;
            using var tex = d.CreateTexture2D(new Texture2DDescription
            {
                Width = W, Height = H, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), BindFlags = BindFlags.RenderTarget,
            });
            using var rtv = d.CreateRenderTargetView(tex);
            g.Render(rtv, new DisplayState(new ViewTransform(), W, H, null, 0, (0, 0, 0), Color: color));
            using var staging = d.CreateTexture2D(new Texture2DDescription
            {
                Width = W, Height = H, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });
            dev.Context.CopyResource(staging, tex);
            var map = dev.Context.Map(staging, 0, MapMode.Read);
            var px = new byte[W * H * 4];
            unsafe
            {
                for (int y = 0; y < H; y++)
                    new ReadOnlySpan<byte>((byte*)map.DataPointer + y * map.RowPitch, W * 4).CopyTo(px.AsSpan(y * W * 4));
            }
            dev.Context.Unmap(staging, 0);
            return px;
        }
    }

    private static Document Ramp()
    {
        var px = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int i = (y * W + x) * 4;
            px[i] = (byte)(x * 4); px[i + 1] = (byte)(255 - x * 4); px[i + 2] = (byte)(y * 16 + x); px[i + 3] = 255;
        }
        return Document.FromBgra(W, H, px);
    }

    [Fact]
    public void The_screen_shows_the_picture_converted_to_the_monitor_profile()
    {
        var doc = Ramp();
        var plain = Render(doc, null);
        Assert.Equal(doc.ToBgra(), plain);                                      // no profile: shown as stored

        var t = new ColorTransform(ColorProfile.DisplayP3, ColorProfile.Srgb); // a P3 picture on an sRGB monitor
        var shown = Render(doc, t);
        var expected = doc.ToBgra();
        t.ApplyBgra(expected);
        int worst = 0;
        for (int i = 0; i < shown.Length; i++) worst = Math.Max(worst, Math.Abs(shown[i] - expected[i]));
        Assert.True(worst <= 1, $"GPU differs from the CPU conversion by {worst}");
        Assert.NotEqual(plain, shown);
    }

    [Fact]
    public void Same_profiles_take_the_fast_path()
    {
        var doc = Ramp();
        Assert.Equal(doc.ToBgra(), Render(doc, new ColorTransform(ColorProfile.Srgb, ColorProfile.Srgb)));
    }
}
