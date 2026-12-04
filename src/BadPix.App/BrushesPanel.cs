using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// The Brushes panel: the built-in brushes (<see cref="BrushLibrary"/>), each with a preview stroke painted by the real
/// brush engine (the CPU reference, so the preview is exactly what the brush does). Click one to use it; the colour
/// stays.
/// </summary>
public sealed class BrushesPanel : StackPanel
{
    private const int PreviewW = 230, PreviewH = 46;
    private static readonly Dictionary<string, BitmapSource> Previews = [];
    private readonly Dictionary<string, Border> _rows = [];

    /// <summary>A brush was picked: the preset (the caller keeps the current colour).</summary>
    public event Action<BrushSettings>? Picked;

    public BrushesPanel()
    {
        foreach (var preset in BrushLibrary.All)
        {
            var name = new TextBlock { Text = preset.Name, FontSize = 12, Margin = new Thickness(2, 0, 0, 2) };
            var image = new Image { Source = Preview(preset), Width = PreviewW, Height = PreviewH, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left };
            var stack = new StackPanel();
            stack.Children.Add(name);
            stack.Children.Add(image);
            var row = new Border
            {
                Child = stack, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 4), CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                ToolTip = Describe(preset),
            };
            row.MouseEnter += (_, _) => { if (row.Tag == null) row.Background = Brush("Bg2"); };
            row.MouseLeave += (_, _) => { if (row.Tag == null) row.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += (_, _) => Picked?.Invoke(preset);
            _rows[preset.Name] = row;
            Children.Add(row);
        }
    }

    /// <summary>Highlights the brush in use (by preset name).</summary>
    public void ShowCurrent(string name)
    {
        foreach (var (n, row) in _rows)
        {
            bool on = n == name;
            row.Tag = on ? true : null;
            row.Background = on ? Brush("AccentDim") : Brushes.Transparent;
            row.BorderBrush = on ? Brush("Accent") : Brushes.Transparent;
        }
    }

    private static string Describe(BrushSettings b)
    {
        var parts = new List<string> { $"{b.Size:0} px" };
        if (b.Tip != "round") parts.Add(BrushTip.Get(b.Tip)!.Name.ToLowerInvariant() + " tip");
        if (b.Grain != null && b.GrainStrength > 0) parts.Add(Grain.Get(b.Grain)!.Name.ToLowerInvariant() + " grain");
        if (b.FollowStroke) parts.Add("follows the stroke");
        if (b.SizeJitter > 0 || b.AngleJitter > 0 || b.Scatter > 0) parts.Add("a little random");
        if (b.PressureFlow) parts.Add("pressure → flow");
        return string.Join(" · ", parts);
    }

    /// <summary>A stroke by this brush: a gentle S with pressure rising, in light paint (made once per brush).</summary>
    private static BitmapSource Preview(BrushSettings preset)
    {
        lock (Previews)
            if (Previews.TryGetValue(preset.Name, out var cached)) return cached;
        var brush = preset with { Size = Math.Clamp(preset.Size, 6, 26), Color = (232, 230, 238), Mode = BrushMode.Paint };
        var doc = Document.CreateBlank(PreviewW, PreviewH, null);
        var builder = new StrokeBuilder(brush, seed: 3);
        var stroke = new ReferenceStroke(doc, brush);
        for (int i = 0; i <= 120; i++)
        {
            double t = i / 120.0;
            foreach (var d in builder.Add(16 + t * (PreviewW - 32), PreviewH / 2.0 + Math.Sin(t * Math.PI * 2) * (PreviewH / 2.0 - 14), (float)(0.25 + 0.75 * Math.Sin(t * Math.PI)), true))
                stroke.Apply(d);
        }
        stroke.Commit("preview");
        var px = ReferenceCompositor.ToBgra8(doc.LayerToRgba16(doc.Layers[0]));
        var bmp = BitmapSource.Create(PreviewW, PreviewH, 96, 96, PixelFormats.Bgra32, null, px, PreviewW * 4);
        bmp.Freeze();
        lock (Previews) Previews[preset.Name] = bmp;
        return bmp;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
