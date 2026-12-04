using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadPix.Canvas;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// The Layers panel: blend mode, opacity and locks of the active layer on top; the stack (top layer first) with
/// visibility, thumbnail and name; buttons for new, duplicate, merge down, move and delete underneath.
/// Every change goes through <see cref="CanvasController.Apply"/>, so it is undoable and reaches the GPU.
/// </summary>
public sealed class LayersPanel : StackPanel
{
    private const int ThumbW = 44, ThumbH = 28;
    private readonly ComboBox _blend = new() { Width = 150, Focusable = false };
    private readonly Slider _opacity = new() { Minimum = 0, Maximum = 100, Width = 110, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _opacityText = new() { Width = 44, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _lockAlpha = Toggle("", "Lock transparency: paint only where there's already something");
    private readonly ToggleButton _lockPixels = Toggle("", "Lock pixels: no painting on this layer");
    private readonly StackPanel _rows = new();
    private readonly Dictionary<Layer, Image> _thumbs = [];
    private CanvasController? _canvas;
    private bool _syncing;

    public LayersPanel()
    {
        foreach (var m in BlendMath.All) _blend.Items.Add(new ComboBoxItem { Content = BlendMath.DisplayName(m), Tag = m });
        _lockAlpha.Content = new TextBlock { Text = "α", FontWeight = FontWeights.Bold, FontSize = 14 };

        var row1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row1.Children.Add(_blend);
        row1.Children.Add(_lockAlpha);
        row1.Children.Add(_lockPixels);
        Children.Add(row1);
        var row2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        row2.Children.Add(new TextBlock { Text = "Opacity", Width = 56, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("TextDim") });
        row2.Children.Add(_opacity);
        row2.Children.Add(_opacityText);
        Children.Add(row2);

        Children.Add(new Border
        {
            BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Background = Brush("Bg0"),
            Child = new ScrollViewer { MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rows },
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(Button("", "New layer (Ctrl+Shift+N)", () => Run(d => LayerOps.Add(d))));
        buttons.Children.Add(Button("", "Duplicate layer (Ctrl+J)", () => Run(LayerOps.Duplicate)));
        buttons.Children.Add(Button("", "Merge down (Ctrl+E)", MergeDown));
        buttons.Children.Add(Button("", "Move layer up (Ctrl+])", () => Run(d => LayerOps.Move(d, +1))));
        buttons.Children.Add(Button("", "Move layer down (Ctrl+[)", () => Run(d => LayerOps.Move(d, -1))));
        buttons.Children.Add(Button("", "Delete layer", () => Run(LayerOps.Delete)));
        Children.Add(buttons);

        _blend.SelectionChanged += (_, _) =>
        {
            if (_syncing || _canvas == null || _blend.SelectedItem is not ComboBoxItem { Tag: BlendMode m }) return;
            var l = _canvas.Document.ActiveLayer;
            _canvas.Apply(LayerOps.SetProperties(_canvas.Document, l, "Blend mode", x => x.Blend = m));
        };
        _opacity.ValueChanged += (_, e) =>
        {
            _opacityText.Text = $"{e.NewValue:0} %";
            if (_syncing || _canvas == null) return;
            var l = _canvas.Document.ActiveLayer;
            _canvas.Apply(LayerOps.SetProperties(_canvas.Document, l, "Layer opacity", x => x.Opacity = (float)e.NewValue / 100, mergeKey: $"opacity:{l.Id}"));
        };
        _lockAlpha.Click += (_, _) => SetLock("Lock transparency", l => l.LockAlpha = _lockAlpha.IsChecked == true);
        _lockPixels.Click += (_, _) => SetLock("Lock pixels", l => l.LockPixels = _lockPixels.IsChecked == true);
    }

    public void Attach(CanvasController canvas)
    {
        _canvas = canvas;
        canvas.LayersChanged += Refresh;
        Refresh();
    }

    /// <summary>Called after edits: refresh the active layer's thumbnail (cheap: samples a few hundred pixels).</summary>
    public void RefreshActiveThumbnail()
    {
        if (_canvas is { } c && _thumbs.TryGetValue(c.Document.ActiveLayer, out var img)) img.Source = Thumbnail(c.Document, c.Document.ActiveLayer);
    }

    private void Run(Func<Document, HistoryStep?> op)
    {
        if (_canvas == null) return;
        _canvas.Apply(op(_canvas.Document));
    }

    private void MergeDown()
    {
        if (_canvas == null) return;
        var d = _canvas.Document;
        int i = d.IndexOf(d.ActiveLayer);
        if (i == 0) { Notice?.Invoke("There's no layer below to merge into."); return; }
        if (!d.ActiveLayer.Visible || !d.Layers[i - 1].Visible) { Notice?.Invoke("Merge down needs both layers visible."); return; }
        Run(LayerOps.MergeDown);
    }

    public event Action<string>? Notice;

    private void SetLock(string label, Action<Layer> change)
    {
        if (_canvas == null) return;
        _canvas.Apply(LayerOps.SetProperties(_canvas.Document, _canvas.Document.ActiveLayer, label, change));
    }

    private void Refresh()
    {
        if (_canvas == null) return;
        var doc = _canvas.Document;
        var active = doc.ActiveLayer;
        _syncing = true;
        _blend.SelectedIndex = Array.IndexOf(BlendMath.All, active.Blend);
        if (Math.Abs(_opacity.Value - active.Opacity * 100) > 0.01) _opacity.Value = active.Opacity * 100;
        _opacityText.Text = $"{active.Opacity * 100:0} %";
        _lockAlpha.IsChecked = active.LockAlpha;
        _lockPixels.IsChecked = active.LockPixels;
        _syncing = false;

        _rows.Children.Clear();
        _thumbs.Clear();
        for (int i = doc.Layers.Count - 1; i >= 0; i--) _rows.Children.Add(Row(doc, doc.Layers[i], doc.Layers[i] == active));
    }

    private FrameworkElement Row(Document doc, Layer layer, bool active)
    {
        var grid = new Grid { Height = 40, Background = active ? Brush("AccentDim") : Brushes.Transparent, Cursor = Cursors.Hand };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ThumbW + 10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var eye = new Button
        {
            Content = new TextBlock { Text = layer.Visible ? "" : "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 14,
                Foreground = layer.Visible ? Brush("Text") : Brush("TextFaint") },
            ToolTip = layer.Visible ? "Hide layer" : "Show layer", Padding = new Thickness(0), Focusable = false, Background = Brushes.Transparent,
        };
        eye.Click += (_, e) =>
        {
            e.Handled = true;
            _canvas?.Apply(LayerOps.SetProperties(doc, layer, layer.Visible ? "Hide layer" : "Show layer", l => l.Visible = !l.Visible));
        };
        grid.Children.Add(eye);

        var thumb = new Image { Width = ThumbW, Height = ThumbH, Source = Thumbnail(doc, layer), Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.NearestNeighbor);
        _thumbs[layer] = thumb;
        var thumbBorder = new Border { Child = thumb, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetColumn(thumbBorder, 1);
        grid.Children.Add(thumbBorder);

        var name = new TextBlock
        {
            Text = layer.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = layer.Visible ? Brush("Text") : Brush("TextFaint"), FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            ToolTip = layer.Blend != BlendMode.Normal || layer.Opacity < 1 ? $"{BlendMath.DisplayName(layer.Blend)} · {layer.Opacity * 100:0} %" : null,
        };
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        if (layer.LockAlpha) badges.Children.Add(new TextBlock { Text = "α", FontWeight = FontWeights.Bold, Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Transparency locked" });
        if (layer.LockPixels) badges.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Pixels locked" });
        if (layer.Blend != BlendMode.Normal) badges.Children.Add(new TextBlock { Text = "fx", Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = BlendMath.DisplayName(layer.Blend) });
        Grid.SetColumn(badges, 3);
        grid.Children.Add(badges);

        grid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { BeginRename(grid, name, doc, layer); e.Handled = true; return; }
            _canvas?.SelectLayer(layer);
        };
        grid.ToolTip = "Double-click to rename";
        return new Border { Child = grid, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private void BeginRename(Grid grid, TextBlock name, Document doc, Layer layer)
    {
        var box = new TextBox { Text = layer.Name, Margin = new Thickness(0, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
        Grid.SetColumn(box, 2);
        Grid.SetColumnSpan(box, 2);
        name.Visibility = Visibility.Collapsed;
        grid.Children.Add(box);
        box.Focus();
        box.SelectAll();
        bool done = false;
        void Finish(bool keep)
        {
            if (done) return;
            done = true;
            string text = box.Text.Trim();
            grid.Children.Remove(box);
            name.Visibility = Visibility.Visible;
            if (keep && text.Length > 0 && text != layer.Name)
                _canvas?.Apply(LayerOps.SetProperties(doc, layer, "Rename layer", l => l.Name = text));
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); e.Handled = true; Keyboard.ClearFocus(); }
            else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; Keyboard.ClearFocus(); }
        };
        box.LostKeyboardFocus += (_, _) => Finish(true);
    }

    /// <summary>A tiny picture of one layer over a checkerboard, sampled from its tiles (nearest pixel).</summary>
    private static BitmapSource Thumbnail(Document doc, Layer layer)
    {
        double scale = Math.Max(doc.Width / (double)ThumbW, doc.Height / (double)ThumbH);
        int w = Math.Max(1, (int)(doc.Width / scale)), h = Math.Max(1, (int)(doc.Height / scale));
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var (b, g, r, a) = Document.PixelOf(layer, Math.Min(doc.Width - 1, (int)((x + 0.5) * scale)), Math.Min(doc.Height - 1, (int)((y + 0.5) * scale)));
            int bg = ((x / 4 + y / 4) & 1) == 0 ? 235 : 200;
            int i = (y * w + x) * 4;
            px[i] = (byte)((b * a + bg * (255 - a)) / 255);
            px[i + 1] = (byte)((g * a + bg * (255 - a)) / 255);
            px[i + 2] = (byte)((r * a + bg * (255 - a)) / 255);
            px[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        bmp.Freeze();
        return bmp;
    }

    private static ToggleButton Toggle(string icon, string tip) => new()
    {
        Content = new TextBlock { Text = icon, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 13 },
        ToolTip = tip, Width = 30, Height = 26, Margin = new Thickness(6, 0, 0, 0), Focusable = false,
    };

    private static Button Button(string icon, string tip, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = icon, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 13 },
            ToolTip = tip, Width = 34, Height = 28, Margin = new Thickness(0, 0, 4, 0), Focusable = false,
        };
        b.Click += (_, _) => click();
        return b;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
