using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BadPix.Core;
using BadPix.Gpu;

namespace BadPix.App;

/// <summary>
/// Image size (scale everything, optionally keeping proportions) or canvas size (add/remove space around the image,
/// with an anchor saying where the image stays).
/// </summary>
public sealed class SizeDialog : Window
{
    private readonly TextBox _w, _h;
    private readonly CheckBox _keep = new() { Content = "Keep proportions", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _error = new() { Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Warn"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ToggleButton[] _anchors = new ToggleButton[9];
    private readonly int _origW, _origH;
    private bool _syncing;

    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    public Anchor Anchor { get; private set; } = Anchor.Center;

    public SizeDialog(bool canvas, int width, int height)
    {
        _origW = width; _origH = height;
        Title = canvas ? "Canvas size" : "Image size";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");

        _w = new TextBox { Text = width.ToString(), Width = 90 };
        _h = new TextBox { Text = height.ToString(), Width = 90 };
        var size = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        size.Children.Add(_w);
        size.Children.Add(new TextBlock { Text = "×", Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        size.Children.Add(_h);
        size.Children.Add(new TextBlock { Text = "px", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = canvas ? $"Now {width} × {height} px. Room is added (transparent) or cut off around the image; nothing is scaled."
                          : $"Now {width} × {height} px. Every layer and mask is scaled.",
            TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("TextDim"),
        });
        root.Children.Add(size);
        if (!canvas)
        {
            root.Children.Add(_keep);
            _w.TextChanged += (_, _) => Keep(fromWidth: true);
            _h.TextChanged += (_, _) => Keep(fromWidth: false);
        }
        else
        {
            root.Children.Add(new TextBlock { Text = "The image stays at:", Margin = new Thickness(0, 12, 0, 4) });
            var grid = new UniformGrid { Rows = 3, Columns = 3, Width = 96, Height = 96, HorizontalAlignment = HorizontalAlignment.Left };
            for (int i = 0; i < 9; i++)
            {
                int k = i;
                var b = new ToggleButton { Margin = new Thickness(2), IsChecked = i == 4, Focusable = false };
                b.Click += (_, _) => { for (int j = 0; j < 9; j++) _anchors[j].IsChecked = j == k; Anchor = (Anchor)k; };
                _anchors[i] = b;
                grid.Children.Add(b);
            }
            root.Children.Add(grid);
        }
        root.Children.Add(_error);
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 8, 0), Style = (Style)Application.Current.FindResource("AccentButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 80 };
        ok.Click += (_, _) => Accept();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => { _w.Focus(); _w.SelectAll(); };
    }

    private void Keep(bool fromWidth)
    {
        if (_syncing || _keep.IsChecked != true) return;
        _syncing = true;
        if (fromWidth && int.TryParse(_w.Text, out var w) && w > 0) _h.Text = Math.Max(1, (int)Math.Round(w * (double)_origH / _origW)).ToString();
        if (!fromWidth && int.TryParse(_h.Text, out var h) && h > 0) _w.Text = Math.Max(1, (int)Math.Round(h * (double)_origW / _origH)).ToString();
        _syncing = false;
    }

    private void Accept()
    {
        if (!int.TryParse(_w.Text, out int w) || !int.TryParse(_h.Text, out int h) || w < 1 || h < 1)
        {
            _error.Text = "Width and height must be whole numbers of pixels.";
            return;
        }
        if (w > Document.MaxEdge || h > Document.MaxEdge || Tile.CountFor(w) * Tile.CountFor(h) > DocumentGpu.MaxCanvasTiles)
        {
            _error.Text = "That's bigger than this version handles (about 11500 × 11500 pixels in total).";
            return;
        }
        PixelWidth = w;
        PixelHeight = h;
        DialogResult = true;
    }
}
