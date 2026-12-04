using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BadPix.Canvas;

namespace BadPix.App;

/// <summary>
/// The Navigator: a small picture of the whole image with the part you're looking at outlined (turned along with a
/// rotated view). Click or drag on it to go there; the slider zooms.
/// </summary>
public sealed class NavigatorPanel : StackPanel
{
    private const double BoxW = 250, BoxH = 160;
    private readonly CanvasController _canvas;
    private readonly Image _picture = new() { Stretch = Stretch.Uniform };
    private readonly Polygon _view = new() { StrokeThickness = 1.5, Fill = Brushes.Transparent, IsHitTestVisible = false };
    private readonly System.Windows.Controls.Canvas _overlay = new() { Width = BoxW, Height = BoxH, Background = Brushes.Transparent, Cursor = Cursors.Hand, ClipToBounds = true };
    private readonly Slider _zoom = new() { Minimum = Math.Log2(0.01), Maximum = Math.Log2(64), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _zoomText = new() { Width = 56, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private bool _syncing;
    private double _scale = 1, _offX, _offY;   // document → panel pixels

    public NavigatorPanel(CanvasController canvas)
    {
        _canvas = canvas;
        _view.SetResourceReference(Shape.StrokeProperty, "Accent");
        var frame = new Grid { Width = BoxW, Height = BoxH, HorizontalAlignment = HorizontalAlignment.Left };
        frame.SetResourceReference(Panel.BackgroundProperty, "Bg0");
        frame.Children.Add(_picture);
        _overlay.Children.Add(_view);
        frame.Children.Add(_overlay);
        Children.Add(frame);

        _overlay.MouseLeftButtonDown += (_, e) => { _overlay.CaptureMouse(); GoTo(e.GetPosition(_overlay)); };
        _overlay.MouseMove += (_, e) => { if (_overlay.IsMouseCaptured) GoTo(e.GetPosition(_overlay)); };
        _overlay.MouseLeftButtonUp += (_, _) => _overlay.ReleaseMouseCapture();

        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0), Width = BoxW, HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(_zoomText, Dock.Right);
        row.Children.Add(_zoomText);
        row.Children.Add(_zoom);
        Children.Add(row);
        _zoomText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        _zoom.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            _canvas.ZoomTo(Math.Pow(2, e.NewValue));
        };
        UpdateView();
    }

    /// <summary>A new picture (8-bit BGRA, any size: it is fitted to the panel).</summary>
    public void SetPicture(byte[] bgra, int w, int h)
    {
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        bmp.Freeze();
        _picture.Source = bmp;
        UpdateView();
    }

    /// <summary>The outline and the zoom slider follow the view (cheap: call on every view change).</summary>
    public void UpdateView()
    {
        var doc = _canvas.Document;
        _scale = Math.Min(BoxW / doc.Width, BoxH / doc.Height);
        _offX = (BoxW - doc.Width * _scale) / 2;
        _offY = (BoxH - doc.Height * _scale) / 2;
        var (vw, vh) = _canvas.ViewSize;
        var pts = new PointCollection();
        foreach (var s in new[] { new Vector2(0, 0), new Vector2(vw, 0), new Vector2(vw, vh), new Vector2(0, vh) })
        {
            var d = _canvas.View.ToDoc(s);
            pts.Add(new Point(_offX + d.X * _scale, _offY + d.Y * _scale));
        }
        _view.Points = pts;
        _syncing = true;
        _zoom.Value = Math.Clamp(Math.Log2(_canvas.View.Zoom), _zoom.Minimum, _zoom.Maximum);
        _syncing = false;
        _zoomText.Text = $"{_canvas.View.Zoom * 100:0.#} %";
    }

    private void GoTo(Point p) => _canvas.CenterOn(new Vector2((float)((p.X - _offX) / _scale), (float)((p.Y - _offY) / _scale)));
}

/// <summary>
/// The Histogram: how many pixels have each brightness, per colour (red, green and blue overlap to white), from a
/// small copy of the picture, plus mean and median brightness. Transparent pixels don't count.
/// </summary>
public sealed class HistogramPanel : StackPanel
{
    private const int W = 256, H = 110;
    private readonly Image _graph = new() { Width = W, Height = H, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _stats = new() { Margin = new Thickness(0, 6, 0, 0), FontSize = 12 };

    public HistogramPanel()
    {
        var frame = new Border { Child = _graph, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left };
        frame.SetResourceReference(Border.BackgroundProperty, "Bg0");
        frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Children.Add(frame);
        Children.Add(_stats);
        _stats.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        Children.Add(new TextBlock
        {
            Text = "From a reduced copy of the picture, so it's quick (and approximate).", FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0), Foreground = (Brush)Application.Current.FindResource("TextFaint"),
        });
    }

    public void SetPicture(byte[] bgra)
    {
        var bins = new long[4, 256];   // R, G, B, brightness
        long count = 0, sum = 0;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            if (bgra[i + 3] == 0) continue;
            int b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
            int l = (r * 54 + g * 183 + b * 19) >> 8;   // Rec. 709 weights
            bins[0, r]++; bins[1, g]++; bins[2, b]++; bins[3, l]++;
            sum += l; count++;
        }
        long max = 1;
        for (int c = 0; c < 3; c++) for (int v = 1; v < 255; v++) max = Math.Max(max, bins[c, v]);   // ends left out: pure black/white would flatten the rest
        var px = new byte[W * H * 4];
        for (int x = 0; x < W; x++)
        {
            int hr = Height(bins[0, x]), hg = Height(bins[1, x]), hb = Height(bins[2, x]);
            for (int y = 0; y < H; y++)
            {
                int fromBottom = H - 1 - y;
                int i = (y * W + x) * 4;
                byte R = (byte)(fromBottom < hr ? 220 : 0), G = (byte)(fromBottom < hg ? 200 : 0), B = (byte)(fromBottom < hb ? 235 : 0);
                if (R + G + B == 0) continue;
                px[i] = B; px[i + 1] = G; px[i + 2] = R; px[i + 3] = 230;
            }
        }
        int Height(long n) => (int)Math.Min(H, Math.Round((double)n / max * (H - 4)));
        var bmp = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgra32, null, px, W * 4);
        bmp.Freeze();
        _graph.Source = bmp;

        long half = count / 2, run = 0;
        int median = 0;
        for (int v = 0; v < 256; v++) { run += bins[3, v]; if (run > half) { median = v; break; } }
        _stats.Text = count == 0 ? "Nothing there yet (all transparent)." : $"Mean {sum / (double)count:0.0} · median {median} (of 255)";
    }
}
