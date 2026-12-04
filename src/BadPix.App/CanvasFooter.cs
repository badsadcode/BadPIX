using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BadPix.App.Commands;
using BadPix.Canvas;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// The bar under the canvas (as in the concept art): view controls on the left (zoom out, the zoom level with presets,
/// zoom in, fit, 100 %, rotate, reset rotation, mirror), the picture's facts on the right (size, depth, colour profile;
/// the profile opens the convert / assign menu).
/// </summary>
public sealed class CanvasFooter : Border
{
    private readonly CanvasController _canvas;
    private readonly CommandRegistry _commands;
    private readonly Button _zoom = new() { MinWidth = 70, Padding = new Thickness(8, 2, 8, 2), Focusable = false, ToolTip = "Zoom: click for presets" };
    private readonly TextBlock _size = Fact(), _depth = Fact();
    private readonly Button _profile = new() { Padding = new Thickness(8, 2, 8, 2), Focusable = false, ToolTip = "The picture's colour profile: click to convert or assign" };
    private readonly StackPanel _left = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

    private static readonly double[] Presets = [0.125, 0.25, 0.5, 0.667, 1, 2, 4, 8];

    public CanvasFooter(CanvasController canvas, CommandRegistry commands)
    {
        _canvas = canvas;
        _commands = commands;
        Height = 34;
        BorderThickness = new Thickness(0, 1, 0, 0);
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(BorderBrushProperty, "BorderBrush");

        _left.Children.Add(Tool("view.zoomOut"));
        _left.Children.Add(_zoom);
        _left.Children.Add(Tool("view.zoomIn"));
        _left.Children.Add(CommandUi.ToolbarSeparator());
        foreach (var id in new[] { "view.fit", "view.actual", "view.rotateLeft", "view.resetRotation", "view.rotateRight", "view.mirror" })
            _left.Children.Add(Tool(id));
        _zoom.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        _zoom.Click += (_, _) => ZoomMenu().IsOpen = true;

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_size);
        right.Children.Add(Dot());
        right.Children.Add(_depth);
        right.Children.Add(Dot());
        right.Children.Add(_profile);
        _profile.Click += (_, _) => ProfileMenu().IsOpen = true;

        var dock = new DockPanel { Margin = new Thickness(6, 0, 10, 0), LastChildFill = false };
        DockPanel.SetDock(_left, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(_left);
        dock.Children.Add(right);
        Child = dock;
        Update();
    }

    /// <summary>Refreshes zoom and the picture's facts (cheap).</summary>
    public void Update()
    {
        var doc = _canvas.Document;
        _zoom.Content = $"{_canvas.View.Zoom * 100:0.#} %";
        _size.Text = $"{doc.Width} × {doc.Height} px";
        _depth.Text = "RGBA/16";
        _profile.Content = doc.Profile.IsSrgb ? "sRGB" : doc.Profile.Name;
        CommandUi.RefreshToolbar(_left);
    }

    private Button Tool(string id)
    {
        var b = CommandUi.ToolbarButton(_commands, id);
        b.Width = 30;
        b.Height = 28;
        return b;
    }

    private ContextMenu ZoomMenu()
    {
        var m = new ContextMenu { PlacementTarget = _zoom, Placement = PlacementMode.Top };
        var fit = new MenuItem { Header = "Fit on screen", InputGestureText = _commands["view.fit"].GestureText };
        fit.Click += (_, _) => _commands.Run("view.fit");
        m.Items.Add(fit);
        m.Items.Add(new Separator());
        foreach (var z in Presets)
        {
            var mi = new MenuItem { Header = $"{z * 100:0.#} %", IsChecked = Math.Abs(_canvas.View.Zoom - z) < 1e-3 };
            mi.Click += (_, _) => _canvas.ZoomTo(z);
            m.Items.Add(mi);
        }
        return m;
    }

    private ContextMenu ProfileMenu()
    {
        var m = new ContextMenu { PlacementTarget = _profile, Placement = PlacementMode.Top };
        m.Items.Add(new MenuItem { Header = _canvas.Document.Profile.Name, IsEnabled = false });
        m.Items.Add(new Separator());
        foreach (var kind in new[] { "convert", "assign" })
            foreach (var p in ColorProfile.BuiltIn)
            {
                string id = $"image.{kind}." + (p == ColorProfile.Srgb ? "srgb" : p == ColorProfile.DisplayP3 ? "displayP3" : "adobeRgb");
                if (!_commands.Contains(id)) continue;
                var mi = new MenuItem { Header = _commands[id].Title, ToolTip = _commands[id].Description };
                mi.Click += (_, _) => _commands.Run(id);
                m.Items.Add(mi);
            }
        m.Items.Insert(m.Items.Count / 2 + 1, new Separator());
        return m;
    }

    private static TextBlock Fact()
    {
        var t = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        return t;
    }

    private static TextBlock Dot()
    {
        var t = new TextBlock { Text = "·", VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        return t;
    }
}
