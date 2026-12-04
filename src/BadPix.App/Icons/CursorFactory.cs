using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadPix.Canvas;

namespace BadPix.App.Icons;

/// <summary>
/// Turns our cursor drawings (Icons/cursors/*.svg: white with a black outline, hotspot in the file) into Windows
/// cursors and hands them to the canvas. Windows has no rotate or eyedropper cursor of its own.
/// </summary>
public static class CursorFactory
{
    public static void Install()
    {
        Use(CanvasCursor.Rotate, "cursor.rotate");
        Use(CanvasCursor.Pick, "cursor.pick");
        Use(CanvasCursor.Move, "cursor.move");
        Use(CanvasCursor.Crop, "cursor.crop");
    }

    private static void Use(CanvasCursor which, string id)
    {
        if (IconLibrary.Cursor(id) is { } art && Create(art) is var h && h != 0) CanvasHost.SetCursor(which, h);
    }

    /// <summary>A 32 × 32 colour cursor: shapes filled white and outlined black, as drawn.</summary>
    public static nint Create(IconArt art)
    {
        const int S = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            double k = S / art.GridSize;
            dc.PushTransform(new ScaleTransform(k, k));
            foreach (var s in art.Shapes)
            {
                var pen = s.Stroke ? new Pen(Brushes.Black, s.StrokeWidth * 1.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round } : null;
                dc.DrawGeometry(s.Fill ? Brushes.White : null, pen, s.Geometry);
            }
            dc.Pop();
        }
        var bmp = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var px = new byte[S * S * 4];
        bmp.CopyPixels(px, S * 4, 0);
        for (int i = 0; i < px.Length; i += 4)   // icons want straight alpha
        {
            int a = px[i + 3];
            if (a is > 0 and < 255) for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Min(255, px[i + c] * 255 / a);
        }
        var hot = art.Hotspot ?? new Point(S / 2.0, S / 2.0);
        nint color = CreateBitmap(S, S, 1, 32, px), mask = CreateBitmap(S, S, 1, 1, new byte[S * S / 8]);
        try
        {
            var info = new IconInfo { fIcon = false, xHotspot = (int)(hot.X * S / art.GridSize), yHotspot = (int)(hot.Y * S / art.GridSize), hbmMask = mask, hbmColor = color };
            return CreateIconIndirect(ref info);
        }
        finally { DeleteObject(color); DeleteObject(mask); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot, yHotspot;
        public nint hbmMask, hbmColor;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte[] bits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);

    [DllImport("user32.dll")]
    private static extern nint CreateIconIndirect(ref IconInfo info);
}
