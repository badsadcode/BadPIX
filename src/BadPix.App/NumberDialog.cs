using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace BadPix.App;

/// <summary>Asks for one number (feather radius, grow by…), with limits.</summary>
public sealed class NumberDialog : Window
{
    private readonly TextBox _box;
    private readonly TextBlock _error = new() { Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Warn"), Margin = new Thickness(0, 8, 0, 0) };
    private readonly double _min, _max;

    public double Value { get; private set; }

    public NumberDialog(string title, string prompt, double initial, double min, double max)
    {
        _min = min; _max = max;
        Title = title;
        Width = 320;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Bg1");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("Text");
        _box = new TextBox { Text = initial.ToString(CultureInfo.CurrentCulture), Margin = new Thickness(0, 6, 0, 0) };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 8, 0), Style = (Style)Application.Current.FindResource("AccentButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 80 };
        ok.Click += (_, _) => Accept();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock { Text = prompt });
        root.Children.Add(_box);
        root.Children.Add(_error);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }

    private void Accept()
    {
        if (!double.TryParse(_box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) &&
            !double.TryParse(_box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v < _min || v > _max)
        {
            _error.Text = $"A number from {_min} to {_max}, please.";
            return;
        }
        Value = v;
        DialogResult = true;
    }
}
