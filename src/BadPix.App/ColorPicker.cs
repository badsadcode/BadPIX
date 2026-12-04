using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using WpfCanvas = System.Windows.Controls.Canvas;

namespace BadPix.App;

/// <summary>
/// A compact colour picker: saturation/value square, hue strip, hex field and recent colours. Values are plain
/// sRGB-encoded bytes (colour management arrives later). Drag in the square or strip; type a hex code; click a swatch.
/// </summary>
public sealed class ColorPicker : StackPanel
{
    private const int SquareSize = 220, StripHeight = 16;
    private readonly WriteableBitmap _squareBmp = new(SquareSize, SquareSize, 96, 96, PixelFormats.Bgr32, null);
    private readonly Image _square = new() { Width = SquareSize, Height = SquareSize, Stretch = Stretch.Fill, Cursor = Cursors.Cross };
    private readonly Image _strip = new() { Width = SquareSize, Height = StripHeight, Stretch = Stretch.Fill, Cursor = Cursors.Hand };
    private readonly WpfCanvas _overlay = new() { Width = SquareSize, Height = SquareSize, IsHitTestVisible = false };
    private readonly Ellipse _marker = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2 };
    private readonly Rectangle _hueMarker = new() { Width = 4, Height = StripHeight + 4, Stroke = Brushes.White, StrokeThickness = 1.5, Fill = Brushes.Transparent };
    private readonly WpfCanvas _stripOverlay = new() { Width = SquareSize, Height = StripHeight, IsHitTestVisible = false, ClipToBounds = false };
    private readonly Border _current = new() { Width = 36, Height = 36, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
    private readonly TextBox _hex = new() { Width = 90, Margin = new Thickness(10, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly WrapPanel _recent = new() { Margin = new Thickness(0, 10, 0, 0), Width = SquareSize };
    private readonly List<Color> _recentColors = [];
    private double _h, _s = 0, _v = 0;
    private bool _updating;

    public event Action<Color>? ColorChanged;

    public Color Color { get; private set; } = Colors.Black;

    public ColorPicker()
    {
        _square.Source = _squareBmp;
        _strip.Source = HueStrip();
        _current.BorderBrush = (Brush)Application.Current.FindResource("BorderBrush");

        var squareHost = new Grid { Width = SquareSize, Height = SquareSize, HorizontalAlignment = HorizontalAlignment.Left };
        squareHost.Children.Add(_square);
        _overlay.Children.Add(_marker);
        squareHost.Children.Add(_overlay);
        Children.Add(squareHost);

        var stripHost = new Grid { Width = SquareSize, Height = StripHeight, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        stripHost.Children.Add(_strip);
        _stripOverlay.Children.Add(_hueMarker);
        stripHost.Children.Add(_stripOverlay);
        Children.Add(stripHost);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(_current);
        row.Children.Add(_hex);
        Children.Add(row);
        Children.Add(_recent);

        Drag(_square, p => { _s = Math.Clamp(p.X / SquareSize, 0, 1); _v = 1 - Math.Clamp(p.Y / SquareSize, 0, 1); FromHsv(); });
        Drag(_strip, p => { _h = Math.Clamp(p.X / SquareSize, 0, 1) * 360; RedrawSquare(); FromHsv(); });
        _hex.LostKeyboardFocus += (_, _) => ApplyHex();
        _hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyHex(); Keyboard.ClearFocus(); } };

        RedrawSquare();
        SetColor(Colors.Black, raise: false);
    }

    /// <summary>Sets the colour from outside (eyedropper, swatch).</summary>
    public void SetColor(Color c, bool raise = true)
    {
        Color = c;
        var (h, s, v) = ToHsv(c);
        if (s > 0 && v > 0) _h = h; // keep the hue when picking greys
        _s = s; _v = v;
        RedrawSquare();
        Sync(raise);
    }

    /// <summary>Remembers a colour that was actually used (called after each stroke).</summary>
    public void AddRecent(Color c)
    {
        _recentColors.Remove(c);
        _recentColors.Insert(0, c);
        if (_recentColors.Count > 14) _recentColors.RemoveAt(_recentColors.Count - 1);
        _recent.Children.Clear();
        foreach (var rc in _recentColors)
        {
            var sw = new Border
            {
                Width = 26, Height = 26, Margin = new Thickness(0, 0, 5, 5), CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(rc), BorderBrush = _current.BorderBrush, BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand, ToolTip = Hex(rc),
            };
            sw.MouseLeftButtonDown += (_, _) => SetColor(rc);
            _recent.Children.Add(sw);
        }
    }

    private void Drag(FrameworkElement el, Action<Point> apply)
    {
        el.MouseLeftButtonDown += (_, e) => { el.CaptureMouse(); apply(e.GetPosition(el)); };
        el.MouseMove += (_, e) => { if (el.IsMouseCaptured) apply(e.GetPosition(el)); };
        el.MouseLeftButtonUp += (_, _) => el.ReleaseMouseCapture();
    }

    private void FromHsv()
    {
        Color = FromHsv(_h, _s, _v);
        Sync(true);
    }

    private void Sync(bool raise)
    {
        _updating = true;
        _current.Background = new SolidColorBrush(Color);
        _hex.Text = Hex(Color);
        WpfCanvas.SetLeft(_marker, _s * SquareSize - 6);
        WpfCanvas.SetTop(_marker, (1 - _v) * SquareSize - 6);
        _marker.Stroke = _v > 0.6 && _s < 0.4 ? Brushes.Black : Brushes.White;
        WpfCanvas.SetLeft(_hueMarker, _h / 360 * SquareSize - 2);
        WpfCanvas.SetTop(_hueMarker, -2);
        _updating = false;
        if (raise) ColorChanged?.Invoke(Color);
    }

    private void ApplyHex()
    {
        if (_updating) return;
        string t = _hex.Text.Trim().TrimStart('#');
        if (t.Length == 6 && uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            SetColor(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v));
        else _hex.Text = Hex(Color);
    }

    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void RedrawSquare()
    {
        var px = new int[SquareSize * SquareSize];
        for (int y = 0; y < SquareSize; y++)
        for (int x = 0; x < SquareSize; x++)
        {
            var c = FromHsv(_h, x / (double)(SquareSize - 1), 1 - y / (double)(SquareSize - 1));
            px[y * SquareSize + x] = c.R << 16 | c.G << 8 | c.B;
        }
        _squareBmp.WritePixels(new Int32Rect(0, 0, SquareSize, SquareSize), px, SquareSize * 4, 0);
    }

    private static BitmapSource HueStrip()
    {
        var px = new int[SquareSize];
        for (int x = 0; x < SquareSize; x++)
        {
            var c = FromHsv(x * 360.0 / SquareSize, 1, 1);
            px[x] = c.R << 16 | c.G << 8 | c.B;
        }
        return BitmapSource.Create(SquareSize, 1, 96, 96, PixelFormats.Bgr32, null, px, SquareSize * 4);
    }

    public static Color FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360 / 60;
        int i = (int)Math.Floor(h);
        double f = h - i, p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        return Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255));
    }

    public static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, max == 0 ? 0 : d / max, max);
    }
}
