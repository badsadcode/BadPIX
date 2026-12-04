using System.Windows;
using System.Windows.Controls;
using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.App;

/// <summary>New canvas: size presets or custom size, white or transparent background.</summary>
public sealed class NewDocumentWindow : Window
{
    private static readonly (string Name, int W, int H)[] Presets =
    [
        ("Full HD · 1920 × 1080", 1920, 1080), ("QHD · 2560 × 1440", 2560, 1440), ("4K · 3840 × 2160", 3840, 2160),
        ("A4 at 300 dpi · 2480 × 3508", 2480, 3508), ("Square · 2048 × 2048", 2048, 2048), ("Texture · 1024 × 1024", 1024, 1024),
        ("Texture · 4096 × 4096", 4096, 4096), ("Thumbnail · 1280 × 720", 1280, 720), ("Pixel art · 64 × 64", 64, 64),
    ];

    private readonly TextBox _w = new() { Text = "2560", Width = 90 }, _h = new() { Text = "1440", Width = 90 };
    private readonly RadioButton _white = new() { Content = "White", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
    private readonly RadioButton _transparent = new() { Content = "Transparent" };
    private readonly TextBlock _error = new() { Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Warn"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };

    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public bool Transparent => _transparent.IsChecked == true;

    public NewDocumentWindow()
    {
        Title = "New image";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");

        var presets = new ComboBox { Margin = new Thickness(0, 4, 0, 14) };
        foreach (var p in Presets) presets.Items.Add(p.Name);
        presets.SelectedIndex = 1;
        presets.SelectionChanged += (_, _) =>
        {
            var p = Presets[presets.SelectedIndex];
            _w.Text = p.W.ToString(); _h.Text = p.H.ToString();
        };

        var size = new StackPanel { Orientation = Orientation.Horizontal };
        size.Children.Add(_w);
        size.Children.Add(new TextBlock { Text = "×", Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        size.Children.Add(_h);
        size.Children.Add(new TextBlock { Text = "px", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var bg = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        bg.Children.Add(_white);
        bg.Children.Add(_transparent);

        var ok = new Button { Content = "Create", IsDefault = true, Width = 90, Margin = new Thickness(0, 0, 8, 0), Style = (Style)Application.Current.FindResource("AccentButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 90 };
        ok.Click += (_, _) => Accept();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = "Preset" });
        root.Children.Add(presets);
        root.Children.Add(new TextBlock { Text = "Size", Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(size);
        root.Children.Add(new TextBlock { Text = "Background", Margin = new Thickness(0, 14, 0, 0) });
        root.Children.Add(bg);
        root.Children.Add(_error);
        root.Children.Add(buttons);
        Content = root;
    }

    private void Accept()
    {
        if (!int.TryParse(_w.Text, out int w) || !int.TryParse(_h.Text, out int h) || w < 1 || h < 1)
        {
            _error.Text = "Width and height must be whole numbers of pixels.";
            return;
        }
        int tiles = Tile.CountFor(w) * Tile.CountFor(h);
        if (w > Document.MaxEdge || h > Document.MaxEdge || tiles > DocumentGpu.MaxCanvasTiles)
        {
            _error.Text = $"That's bigger than this version handles (about 11500 × 11500 pixels in total). Bigger canvases are planned.";
            return;
        }
        PixelWidth = w;
        PixelHeight = h;
        DialogResult = true;
    }
}
