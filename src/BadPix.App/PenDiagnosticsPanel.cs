using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BadPix.Core;

namespace BadPix.App;

/// <summary>What the pen really reports: backend, capabilities, pressure, tilt, sample rate, latency. A dockable panel.</summary>
public sealed class PenDiagnosticsPanel : StackPanel
{
    private readonly Dictionary<string, TextBlock> _values = [];
    private readonly Border _bar = new() { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(4) };

    public PenDiagnosticsPanel()
    {
        _bar.SetResourceReference(Border.BackgroundProperty, "Accent");
        Children.Add(new TextBlock
        {
            Text = "Move or press your pen on the canvas. Everything here is what the device really reports.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 10),
            Foreground = (Brush)Application.Current.FindResource("TextFaint"),
        });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] rows = ["Input", "Reports", "Pressure", "Peak pressure", "Tilt X / Y", "Rotation", "Samples / s", "Pen → screen", "Frame", "Stroke commit", "GPU tiles", "WinTab"];
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition());
            var key = new TextBlock { Text = rows[i], Margin = new Thickness(0, 2, 10, 2), Foreground = (Brush)Application.Current.FindResource("TextDim") };
            Grid.SetRow(key, i);
            grid.Children.Add(key);
            var val = new TextBlock { Text = "—", Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont") };
            _values[rows[i]] = val;
            FrameworkElement cell = val;
            if (rows[i] == "Pressure")
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new Border { Width = 90, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center, Child = _bar,
                    Background = (Brush)Application.Current.FindResource("Bg3") });
                val.Margin = new Thickness(8, 2, 0, 2);
                sp.Children.Add(val);
                cell = sp;
            }
            if (rows[i] == "WinTab") val.FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
            Grid.SetRow(cell, i);
            Grid.SetColumn(cell, 1);
            grid.Children.Add(cell);
        }
        Children.Add(grid);
    }

    public void Set(string row, string text) => _values[row].Text = text;

    public void ShowSample(InputSample s, float peak)
    {
        Set("Input", $"{s.Backend switch { InputBackend.WindowsInk => "Windows Ink", InputBackend.WinTab => "WinTab", _ => s.Backend.ToString() }} · {s.Kind}");
        var caps = new List<string>();
        if (s.Caps.HasFlag(InputCaps.Pressure)) caps.Add("pressure");
        if (s.Caps.HasFlag(InputCaps.Tilt)) caps.Add("tilt");
        if (s.Caps.HasFlag(InputCaps.Rotation)) caps.Add("rotation");
        if (s.Caps.HasFlag(InputCaps.Hover)) caps.Add("hover");
        Set("Reports", caps.Count > 0 ? string.Join(", ", caps) : "position only");
        Set("Pressure", s.HasPressure ? $"{s.Pressure:0.000}" : "n/a");
        _bar.Width = s.HasPressure ? 90 * s.Pressure : 0;
        Set("Peak pressure", peak > 0 ? $"{peak:0.000}" : "—");
        Set("Tilt X / Y", s.Caps.HasFlag(InputCaps.Tilt) ? $"{s.TiltX:0}° / {s.TiltY:0}°" : "not reported");
        Set("Rotation", s.Caps.HasFlag(InputCaps.Rotation) ? $"{s.Rotation:0}°" : "not reported");
    }
}
