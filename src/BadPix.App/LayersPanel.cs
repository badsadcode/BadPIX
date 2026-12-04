using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BadPix.Canvas;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// The Layers panel: blend mode, opacity and locks of the active layer on top; the tree (top first, groups indented and
/// foldable) with visibility, thumbnails (pixels and mask) and name; buttons underneath. Click a layer's picture to paint
/// its pixels, its mask thumbnail to paint the mask (Shift+click the mask to switch it off and on).
/// Every change goes through <see cref="CanvasController.Apply"/>, so it is undoable and reaches the GPU.
/// </summary>
public sealed class LayersPanel : StackPanel
{
    private const int ThumbW = 44, ThumbH = 28;
    private readonly ComboBox _blend = new() { Width = 150, Focusable = false };
    private readonly Slider _opacity = new() { Minimum = 0, Maximum = 100, Width = 110, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _opacityText = new() { Width = 44, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _lockAlpha = Toggle("layer.lockAlpha", "Lock transparency: paint only where there's already something");
    private readonly ToggleButton _lockPixels = Toggle("layer.lockPixels", "Lock pixels: no painting on this layer");
    private readonly StackPanel _rows = new();
    private readonly Grid _rowsHost = new() { Background = Brushes.Transparent };
    private readonly System.Windows.Controls.Canvas _dropMarks = new() { IsHitTestVisible = false };
    private readonly Rectangle _dropLine = new() { Height = 3, RadiusX = 1.5, RadiusY = 1.5, Visibility = Visibility.Collapsed };
    private readonly Rectangle _dropBox = new() { StrokeThickness = 2, RadiusX = 3, RadiusY = 3, Visibility = Visibility.Collapsed };
    /// <summary>The rows on screen, top first, with their layers (for drag and drop).</summary>
    private readonly List<(FrameworkElement Row, Layer Layer, int Depth)> _rowMap = [];
    private readonly Dictionary<Layer, Image> _thumbs = [];
    private CanvasController? _canvas;
    private bool _syncing;

    public LayersPanel()
    {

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
            Child = new ScrollViewer { MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rowsHost },
        });
        _rowsHost.Children.Add(_rows);
        _rowsHost.Children.Add(_dropMarks);
        _dropLine.SetResourceReference(Shape.FillProperty, "Accent");
        _dropBox.SetResourceReference(Shape.StrokeProperty, "Accent");
        _dropMarks.Children.Add(_dropLine);
        _dropMarks.Children.Add(_dropBox);
        AttachLayerDrag();

        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };   // wraps in a narrow panel instead of cutting buttons off
        buttons.Children.Add(Button("layer.new", "New layer (Ctrl+Shift+N)", () => Run(d => LayerOps.Add(d))));
        buttons.Children.Add(Button("layer.newGroup", "New group (Ctrl+G puts the active layer in a group)", () => Run(LayerOps.AddGroup)));
        buttons.Children.Add(AdjustmentButton());
        buttons.Children.Add(Button("layer.addMask", "Add a mask (white shows, black hides)", () => Run(LayerOps.AddMask)));
        buttons.Children.Add(Button("layer.duplicate", "Duplicate layer (Ctrl+J)", () => Run(LayerOps.Duplicate)));
        buttons.Children.Add(Button("layer.mergeDown", "Merge down (Ctrl+E)", MergeDown));
        buttons.Children.Add(Button("layer.moveUp", "Move layer up (Ctrl+])", () => Run(d => LayerOps.Move(d, +1))));
        buttons.Children.Add(Button("layer.moveDown", "Move layer down (Ctrl+[)", () => Run(d => LayerOps.Move(d, -1))));
        buttons.Children.Add(Button("layer.delete", "Delete layer or group", () => Run(LayerOps.Delete)));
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

    /// <summary>Called after edits: refresh the active layer's thumbnails (cheap: samples a few hundred pixels).</summary>
    public void RefreshActiveThumbnail()
    {
        if (_canvas is not { } c) return;
        var l = c.Document.ActiveLayer;
        if (_thumbs.TryGetValue(l, out var img)) img.Source = Thumbnail(c.Document, l.Tiles, false);
        if (l.Mask != null && _maskThumbs.TryGetValue(l, out var m)) m.Source = Thumbnail(c.Document, l.Mask.Tiles, true);
    }

    private void Run(Func<Document, HistoryStep?> op)
    {
        if (_canvas == null) return;
        _canvas.Apply(op(_canvas.Document));
    }

    private void MergeDown()
    {
        if (_canvas == null) return;
        if (!LayerOps.CanMergeDown(_canvas.Document, out var why)) { Notice?.Invoke(why); return; }
        Run(LayerOps.MergeDown);
    }

    public event Action<string>? Notice;
    public event Action<Adjustment>? AddAdjustmentRequested;
    /// <summary>Double-click on an adjustment layer: show its settings.</summary>
    public event Action? ShowAdjustmentsRequested;

    /// <summary>A menu of adjustments; picking one adds an adjustment layer.</summary>
    private Button AdjustmentButton()
    {
        var b = new Button
        {
            Content = new Icons.Icon("layer.newAdjustment", 16),
            ToolTip = "New adjustment layer", Width = 29, Height = 28, Margin = new Thickness(0, 0, 2, 2), Focusable = false,
        };
        var menu = new ContextMenu { PlacementTarget = b, Placement = PlacementMode.Top };
        foreach (var a in Adjustment.Defaults)
        {
            var mi = new MenuItem { Header = a.Title, ToolTip = AdjustmentsPanel.Describe(a),
                Icon = new Icons.Icon(AdjustmentsPanel.IconOf(a), 16) };
            mi.Click += (_, _) => AddAdjustmentRequested?.Invoke(a);
            menu.Items.Add(mi);
        }
        b.Click += (_, _) => menu.IsOpen = true;
        return b;
    }

    private void SetLock(string label, Action<Layer> change)
    {
        if (_canvas == null) return;
        _canvas.Apply(LayerOps.SetProperties(_canvas.Document, _canvas.Document.ActiveLayer, label, change));
    }

    /// <summary>Rebuilds the rows (also after the accent colour changes).</summary>
    public void Refresh()
    {
        if (_canvas == null) return;
        var doc = _canvas.Document;
        var active = doc.ActiveLayer;
        _syncing = true;
        var modes = active.IsGroup ? BlendMath.ForGroups : BlendMath.All;
        if (_blend.Items.Count != modes.Length)
        {
            _blend.Items.Clear();
            foreach (var m in modes) _blend.Items.Add(new ComboBoxItem { Content = BlendMath.DisplayName(m), Tag = m });
        }
        _blend.SelectedIndex = Array.IndexOf(modes, active.Blend);
        if (Math.Abs(_opacity.Value - active.Opacity * 100) > 0.01) _opacity.Value = active.Opacity * 100;
        _opacityText.Text = $"{active.Opacity * 100:0} %";
        _lockAlpha.IsChecked = active.LockAlpha;
        _lockAlpha.IsEnabled = active.HasPixels;
        _lockPixels.IsChecked = active.LockPixels;
        _syncing = false;

        _rows.Children.Clear();
        _rowMap.Clear();
        _thumbs.Clear();
        _maskThumbs.Clear();
        AddRows(doc, doc.Layers, 0, active);
    }

    private readonly Dictionary<Layer, Image> _maskThumbs = [];

    private void AddRows(Document doc, IReadOnlyList<Layer> list, int depth, Layer active)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var l = list[i];
            var row = Row(doc, l, l == active, depth);
            _rows.Children.Add(row);
            _rowMap.Add((row, l, depth));
            if (l.IsGroup && !l.Collapsed) AddRows(doc, l.Children, depth + 1, active);
        }
    }

    private FrameworkElement Row(Document doc, Layer layer, bool active, int depth)
    {
        bool editingMask = active && doc.EditMask;
        bool shown = doc.IsEffectivelyVisible(layer);
        var grid = new Grid { Height = 40, Background = active ? Brush("AccentDim") : Brushes.Transparent, Cursor = Cursors.Hand };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(depth * 14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var eye = new Button
        {
            Content = new Icons.Icon(layer.Visible ? "layer.visible" : "layer.hidden", 16) { Foreground = layer.Visible ? Brush("Text") : Brush("TextFaint") },
            ToolTip = layer.Visible ? "Hide" : "Show", Padding = new Thickness(0), Focusable = false, Background = Brushes.Transparent,
        };
        eye.Click += (_, e) =>
        {
            e.Handled = true;
            _canvas?.Apply(LayerOps.SetProperties(doc, layer, layer.Visible ? "Hide layer" : "Show layer", l => l.Visible = !l.Visible));
        };
        grid.Children.Add(eye);

        var pictures = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        if (layer.IsGroup)
        {
            var fold = new Button
            {
                Content = new Icons.Icon(layer.Collapsed ? "layer.folded" : "layer.unfolded", 14),
                Width = 20, Padding = new Thickness(0), Focusable = false, Background = Brushes.Transparent, ToolTip = layer.Collapsed ? "Unfold" : "Fold",
            };
            fold.Click += (_, e) => { e.Handled = true; layer.Collapsed = !layer.Collapsed; Refresh(); };
            pictures.Children.Add(fold);
            pictures.Children.Add(new Border
            {
                Width = ThumbW - 20, Height = ThumbH, Margin = new Thickness(0, 0, 0, 0),
                Child = new Icons.Icon("layer.group", 20) { Foreground = Brush("TextDim"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            });
        }
        else if (layer.Adjustment is { } adj)
        {
            var icon = new Border
            {
                Width = ThumbW, Height = ThumbH, BorderThickness = new Thickness(2), BorderBrush = Brush("BorderBrush"), Background = Brush("Bg1"),
                ToolTip = $"{adj.Title}: double-click for its settings",
                Child = new Icons.Icon(AdjustmentsPanel.IconOf(adj), 18) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            icon.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _canvas?.SelectLayer(layer, mask: true);
                if (e.ClickCount == 2) ShowAdjustmentsRequested?.Invoke();
            };
            pictures.Children.Add(icon);
        }
        else
        {
            var thumb = new Image { Width = ThumbW, Height = ThumbH, Source = Thumbnail(doc, layer.Tiles, false), Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.NearestNeighbor);
            _thumbs[layer] = thumb;
            var pix = new Border { Child = thumb, BorderThickness = new Thickness(2), BorderBrush = active && !editingMask ? Brush("Accent") : Brush("BorderBrush"),
                ToolTip = "Paint the layer's pixels" };
            pix.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) { _canvas?.SelectLayer(layer, mask: false); e.Handled = true; } };
            pictures.Children.Add(pix);
        }
        if (layer.Mask != null)
        {
            var mthumb = new Image { Width = ThumbH, Height = ThumbH, Source = Thumbnail(doc, layer.Mask.Tiles, true), Stretch = Stretch.Uniform,
                Opacity = layer.MaskEnabled ? 1 : 0.35 };
            RenderOptions.SetBitmapScalingMode(mthumb, BitmapScalingMode.NearestNeighbor);
            _maskThumbs[layer] = mthumb;
            var mb = new Border
            {
                Child = mthumb, BorderThickness = new Thickness(2), Margin = new Thickness(4, 0, 0, 0),
                BorderBrush = editingMask ? Brush("Accent") : Brush("BorderBrush"),
                ToolTip = layer.MaskEnabled ? "Paint the mask (white shows, black hides). Shift+click: switch it off" : "Mask switched off. Shift+click: switch it on",
            };
            mb.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    _canvas?.Apply(LayerOps.SetProperties(doc, layer, layer.MaskEnabled ? "Disable mask" : "Enable mask", l => l.MaskEnabled = !l.MaskEnabled));
                else _canvas?.SelectLayer(layer, mask: true);
            };
            pictures.Children.Add(mb);
        }
        Grid.SetColumn(pictures, 2);
        grid.Children.Add(pictures);

        var name = new TextBlock
        {
            Text = layer.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = shown ? Brush("Text") : Brush("TextFaint"), FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            ToolTip = layer.Blend is not (BlendMode.Normal or BlendMode.PassThrough) || layer.Opacity < 1 ? $"{BlendMath.DisplayName(layer.Blend)} · {layer.Opacity * 100:0} %" : null,
        };
        Grid.SetColumn(name, 3);
        grid.Children.Add(name);

        var badges = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        if (layer.LockAlpha) badges.Children.Add(new Icons.Icon("layer.lockAlpha", 14) { Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Transparency locked" });
        if (layer.LockPixels) badges.Children.Add(new Icons.Icon("layer.lockPixels", 14) { Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Locked" });
        if (layer.Blend is not (BlendMode.Normal or BlendMode.PassThrough)) badges.Children.Add(new TextBlock { Text = "fx", Foreground = Brush("TextDim"), Margin = new Thickness(4, 0, 0, 0), ToolTip = BlendMath.DisplayName(layer.Blend) });
        Grid.SetColumn(badges, 4);
        grid.Children.Add(badges);

        grid.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { BeginRename(grid, name, doc, layer); e.Handled = true; return; }
            _canvas?.SelectLayer(layer, mask: active && doc.EditMask);
        };
        grid.ToolTip = "Double-click to rename";
        return new Border { Child = grid, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    // ------------------------------------------------------------------ drag and drop

    /// <summary>
    /// Drag a row to move the layer: a line shows where it lands (between rows, indented to the level it would join), a
    /// box around a group means "into this group, on top". Esc cancels. One undoable step.
    /// </summary>
    private void AttachLayerDrag()
    {
        Layer? dragged = null;
        Point start = default;
        bool dragging = false;
        void End()
        {
            dragging = false;
            dragged = null;
            Mouse.OverrideCursor = null;
            _dropLine.Visibility = _dropBox.Visibility = Visibility.Collapsed;
            if (_rowsHost.IsMouseCaptured) _rowsHost.ReleaseMouseCapture();
        }
        _rowsHost.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var p = e.GetPosition(_rowsHost);
            dragged = RowAt(p.Y)?.Layer;
            start = p;
        };
        _rowsHost.PreviewMouseMove += (_, e) =>
        {
            if (dragged == null || _canvas == null) return;
            if (e.LeftButton != MouseButtonState.Pressed || Keyboard.IsKeyDown(Key.Escape)) { End(); return; }
            var p = e.GetPosition(_rowsHost);
            if (!dragging)
            {
                if (Math.Abs(p.Y - start.Y) < 6) return;
                dragging = true;
                _rowsHost.CaptureMouse();
                Mouse.OverrideCursor = Cursors.SizeNS;
            }
            ShowDrop(DropAt(_canvas.Document, dragged, p.Y));
        };
        _rowsHost.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!dragging || dragged == null || _canvas == null) { dragged = null; return; }
            e.Handled = true;
            var layer = dragged;
            var t = DropAt(_canvas.Document, layer, e.GetPosition(_rowsHost).Y);
            End();
            if (t is { } drop) _canvas.Apply(LayerOps.MoveTo(_canvas.Document, layer, drop.Group, drop.Index));
        };
        _rowsHost.LostMouseCapture += (_, _) => { if (dragging) End(); };
    }

    private (FrameworkElement Row, Layer Layer, int Depth, Rect Bounds)? RowAt(double y)
    {
        foreach (var (row, layer, depth) in _rowMap)
        {
            var b = row.TransformToAncestor(_rowsHost).TransformBounds(new Rect(row.RenderSize));
            if (y >= b.Top && y < b.Bottom) return (row, layer, depth, b);
        }
        return null;
    }

    /// <summary>A place in the tree: into <see cref="Group"/> (null: top level) at <see cref="Index"/>, and how to show it.</summary>
    private readonly record struct LayerDrop(Layer? Group, int Index, double LineY, int Depth, Rect? Box);

    private LayerDrop? DropAt(Document doc, Layer dragged, double y)
    {
        LayerDrop? d;
        if (_rowMap.Count == 0) return null;
        var first = _rowMap[0].Row.TransformToAncestor(_rowsHost).TransformBounds(new Rect(_rowMap[0].Row.RenderSize));
        if (y < first.Top) d = new LayerDrop(null, doc.Layers.Count, first.Top, 0, null);
        else if (RowAt(y) is not { } hit)
        {
            var last = _rowMap[^1].Row.TransformToAncestor(_rowsHost).TransformBounds(new Rect(_rowMap[^1].Row.RenderSize));
            d = new LayerDrop(null, 0, last.Bottom, 0, null);
        }
        else
        {
            var (_, l, depth, b) = hit;
            var parent = doc.ParentOf(l);
            int i = doc.IndexOf(l);
            double f = (y - b.Top) / b.Height;
            if (l.IsGroup && f > 0.25 && f < 0.75) d = new LayerDrop(l, l.Children.Count, 0, depth + 1, b);
            else if (f < 0.5) d = new LayerDrop(parent, i + 1, b.Top, depth, null);
            else if (l.IsGroup && !l.Collapsed && l.Children.Count > 0) d = new LayerDrop(l, l.Children.Count, b.Bottom, depth + 1, null);   // just under an open group: its top
            else d = new LayerDrop(parent, i, b.Bottom, depth, null);
        }
        return LayerOps.CanMoveInto(doc, dragged, d.Value.Group) ? d : null;
    }

    private void ShowDrop(LayerDrop? d)
    {
        _dropLine.Visibility = _dropBox.Visibility = Visibility.Collapsed;
        if (d is not { } drop) return;
        if (drop.Box is { } box)
        {
            System.Windows.Controls.Canvas.SetLeft(_dropBox, box.Left + 1); System.Windows.Controls.Canvas.SetTop(_dropBox, box.Top + 1);
            _dropBox.Width = Math.Max(0, box.Width - 2); _dropBox.Height = Math.Max(0, box.Height - 2);
            _dropBox.Visibility = Visibility.Visible;
            return;
        }
        double left = 30 + drop.Depth * 14;
        System.Windows.Controls.Canvas.SetLeft(_dropLine, left); System.Windows.Controls.Canvas.SetTop(_dropLine, drop.LineY - 1.5);
        _dropLine.Width = Math.Max(20, _rowsHost.ActualWidth - left - 6);
        _dropLine.Visibility = Visibility.Visible;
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

    /// <summary>A tiny picture of a layer (over a checkerboard) or of a mask (grey), sampled from its tiles (nearest pixel).</summary>
    private static BitmapSource Thumbnail(Document doc, TileSet tiles, bool mask)
    {
        int tw = mask ? ThumbH : ThumbW;
        double scale = Math.Max(doc.Width / (double)tw, doc.Height / (double)ThumbH);
        int w = Math.Max(1, (int)(doc.Width / scale)), h = Math.Max(1, (int)(doc.Height / scale));
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int sx = Math.Min(doc.Width - 1, (int)((x + 0.5) * scale)), sy = Math.Min(doc.Height - 1, (int)((y + 0.5) * scale));
            var t = tiles.Get(new TileKey(sx / Tile.Size, sy / Tile.Size));
            int ti = Tile.Index(sx % Tile.Size, sy % Tile.Size);
            byte b, g, r, a;
            if (t != null) { var p = t.Values; (r, g, b, a) = (Px.To8(p[ti]), Px.To8(p[ti + 1]), Px.To8(p[ti + 2]), Px.To8(p[ti + 3])); }
            else (b, g, r, a) = tiles.WhiteByDefault ? ((byte)255, (byte)255, (byte)255, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0);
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
        Content = new Icons.Icon(icon, 16),
        ToolTip = tip, Width = 30, Height = 26, Margin = new Thickness(6, 0, 0, 0), Focusable = false,
    };

    private static Button Button(string icon, string tip, Action click)
    {
        var b = new Button
        {
            Content = new Icons.Icon(icon, 16),
            ToolTip = tip, Width = 29, Height = 28, Margin = new Thickness(0, 0, 2, 2), Focusable = false,
        };
        b.Click += (_, _) => click();
        return b;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
