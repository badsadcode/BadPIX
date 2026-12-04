using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BadPix.Canvas;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// The Adjustments panel. With an adjustment layer active it shows that adjustment's settings (sliders, or the curve
/// editor), live: every change is an undoable step (a slider drag counts as one) that only recolours the composite.
/// Otherwise it lists the adjustments, and clicking one adds an adjustment layer above the active layer.
/// </summary>
public sealed class AdjustmentsPanel : StackPanel
{
    private CanvasController? _canvas;
    private Layer? _shownLayer;
    private Type? _shownType;
    private readonly List<Action> _sync = [];   // puts the current settings into the controls
    private bool _syncing;
    private int _curveChannel;                   // 0 all, 1 red, 2 green, 3 blue
    private int _tone = 1;                       // colour balance: 0 shadows, 1 midtones, 2 highlights

    /// <summary>Asks for a new adjustment layer (the main window adds it and brings this panel forward).</summary>
    public event Action<Adjustment>? AddRequested;

    public void Attach(CanvasController canvas)
    {
        _canvas = canvas;
        canvas.LayersChanged += Refresh;
        Refresh();
    }

    private Layer? Active => _canvas?.Document.ActiveLayer is { IsAdjustment: true } l ? l : null;

    private void Refresh()
    {
        var l = Active;
        if (l == null)
        {
            if (_shownLayer != null || Children.Count == 0) BuildPicker();
            return;
        }
        if (l != _shownLayer || l.Adjustment!.GetType() != _shownType) Build(l);
        else Sync();
    }

    private void Sync()
    {
        _syncing = true;
        try { foreach (var s in _sync) s(); }
        finally { _syncing = false; }
    }

    private T Cur<T>() where T : Adjustment => (T)Active!.Adjustment!;

    private void Set(Adjustment a)
    {
        if (_syncing || _canvas == null || Active is not { } l || a.Equals(l.Adjustment)) return;
        _canvas.Apply(LayerOps.SetAdjustment(_canvas.Document, l, a));
    }

    // ------------------------------------------------------------------ nothing selected: the list

    private void BuildPicker()
    {
        _shownLayer = null;
        _shownType = null;
        _sync.Clear();
        Children.Clear();
        Children.Add(new TextBlock
        {
            Text = "Adjustment layers recolour everything below them without touching any pixels. Change them, hide them, " +
                   "or paint their mask to choose where they apply.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFaint"), FontSize = 12, Margin = new Thickness(0, 0, 0, 10),
        });
        foreach (var a in Adjustment.Defaults)
        {
            var b = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new Icons.Icon(IconOf(a), 16) { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = a.Title },
                    },
                },
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 4),
                Focusable = false, ToolTip = Describe(a),
            };
            b.Click += (_, _) => AddRequested?.Invoke(a);
            Children.Add(b);
        }
    }

    /// <summary>The adjustment's icon ("adjust.levels"); also its command id and its name in project files.</summary>
    public static string IconOf(Adjustment a) => "adjust." + a switch
    {
        LevelsAdjustment => "levels",
        CurvesAdjustment => "curves",
        HueSaturationAdjustment => "hueSaturation",
        ExposureAdjustment => "exposure",
        ColorBalanceAdjustment => "colorBalance",
        BrightnessContrastAdjustment => "brightnessContrast",
        InvertAdjustment => "invert",
        _ => "levels",
    };

    public static string Describe(Adjustment a) => a switch
    {
        LevelsAdjustment => "Set the darkest and brightest points and the midtones",
        CurvesAdjustment => "Shape the tones with a curve, for all colours or one at a time",
        HueSaturationAdjustment => "Shift colours around the colour wheel, make them stronger or greyer",
        ExposureAdjustment => "Brighter or darker like a camera's exposure, in real light",
        ColorBalanceAdjustment => "Push shadows, midtones and highlights towards a colour",
        BrightnessContrastAdjustment => "The simple one",
        InvertAdjustment => "A negative",
        _ => "",
    };

    // ------------------------------------------------------------------ an adjustment layer: its settings

    private void Build(Layer layer)
    {
        _shownLayer = layer;
        _shownType = layer.Adjustment!.GetType();
        _sync.Clear();
        Children.Clear();
        var a = layer.Adjustment;

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var reset = new Button { Content = "Reset", Padding = new Thickness(10, 2, 10, 2), Focusable = false, ToolTip = "Back to the settings that change nothing" };
        reset.Click += (_, _) => Set(Adjustment.Defaults.First(d => d.GetType() == _shownType));
        DockPanel.SetDock(reset, Dock.Right);
        head.Children.Add(reset);
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new Icons.Icon(IconOf(a), 18) { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(new TextBlock { Text = a.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(title);
        Children.Add(head);

        switch (a)
        {
            case LevelsAdjustment:
                Slider("Input black", 0, 255, 0, () => Cur<LevelsAdjustment>().InBlack * 255, v => Set(Cur<LevelsAdjustment>() with { InBlack = (float)v / 255 }), "0");
                Slider("Input white", 0, 255, 255, () => Cur<LevelsAdjustment>().InWhite * 255, v => Set(Cur<LevelsAdjustment>() with { InWhite = (float)v / 255 }), "0");
                Slider("Midtones", -3.32, 3.32, 0, () => Math.Log2(Cur<LevelsAdjustment>().Gamma), v => Set(Cur<LevelsAdjustment>() with { Gamma = (float)Math.Pow(2, v) }),
                    format: v => $"{Math.Pow(2, v):0.00}");
                Slider("Output black", 0, 255, 0, () => Cur<LevelsAdjustment>().OutBlack * 255, v => Set(Cur<LevelsAdjustment>() with { OutBlack = (float)v / 255 }), "0");
                Slider("Output white", 0, 255, 255, () => Cur<LevelsAdjustment>().OutWhite * 255, v => Set(Cur<LevelsAdjustment>() with { OutWhite = (float)v / 255 }), "0");
                break;

            case CurvesAdjustment:
                BuildCurves();
                break;

            case HueSaturationAdjustment:
                Slider("Hue", -180, 180, 0, () => Cur<HueSaturationAdjustment>().Hue, v => Set(Cur<HueSaturationAdjustment>() with { Hue = (float)v }), "0", "°");
                Slider("Saturation", -100, 100, 0, () => Cur<HueSaturationAdjustment>().Saturation * 100, v => Set(Cur<HueSaturationAdjustment>() with { Saturation = (float)v / 100 }), "0");
                Slider("Lightness", -100, 100, 0, () => Cur<HueSaturationAdjustment>().Lightness * 100, v => Set(Cur<HueSaturationAdjustment>() with { Lightness = (float)v / 100 }), "0");
                break;

            case ExposureAdjustment:
                Slider("Exposure", -5, 5, 0, () => Cur<ExposureAdjustment>().Exposure, v => Set(Cur<ExposureAdjustment>() with { Exposure = (float)v }), "+0.00;-0.00;0.00", " stops");
                Slider("Offset", -0.25, 0.25, 0, () => Cur<ExposureAdjustment>().Offset, v => Set(Cur<ExposureAdjustment>() with { Offset = (float)v }), "+0.000;-0.000;0.000");
                Slider("Gamma", -3.32, 3.32, 0, () => Math.Log2(Cur<ExposureAdjustment>().Gamma), v => Set(Cur<ExposureAdjustment>() with { Gamma = (float)Math.Pow(2, v) }),
                    format: v => $"{Math.Pow(2, v):0.00}");
                break;

            case ColorBalanceAdjustment:
                BuildColorBalance();
                break;

            case BrightnessContrastAdjustment:
                Slider("Brightness", -100, 100, 0, () => Cur<BrightnessContrastAdjustment>().Brightness * 100, v => Set(Cur<BrightnessContrastAdjustment>() with { Brightness = (float)v / 100 }), "0");
                Slider("Contrast", -100, 100, 0, () => Cur<BrightnessContrastAdjustment>().Contrast * 100, v => Set(Cur<BrightnessContrastAdjustment>() with { Contrast = (float)v / 100 }), "0");
                break;

            case InvertAdjustment:
                Children.Add(new TextBlock
                {
                    Text = "Nothing to set: it simply inverts. Lower the layer's opacity, change its blend mode or paint its mask to soften it.",
                    TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextDim"),
                });
                break;
        }
        Children.Add(new TextBlock
        {
            Text = "Paint on the canvas to edit this layer's mask: black hides the adjustment, white shows it. Double-click a slider to reset it.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFaint"), FontSize = 11.5, Margin = new Thickness(0, 12, 0, 0),
        });
        Sync();
    }

    /// <summary>A labelled slider; double-click puts it back to <paramref name="reset"/>.</summary>
    private void Slider(string label, double min, double max, double reset, Func<double> get, Action<double> set,
        string number = "0.00", string unit = "", Func<double, string>? format = null, string? leftLabel = null, string? rightLabel = null)
    {
        format ??= v => v.ToString(number) + unit;
        var value = new TextBlock { Width = 70, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontFamily = (FontFamily)Application.Current.FindResource("MonoFont") };
        var slider = new Slider { Minimum = min, Maximum = max, Focusable = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        slider.ValueChanged += (_, e) => { value.Text = format(e.NewValue); if (!_syncing) set(e.NewValue); };
        slider.MouseDoubleClick += (_, _) => slider.Value = reset;

        var top = new DockPanel();
        DockPanel.SetDock(value, Dock.Right);
        top.Children.Add(value);
        top.Children.Add(new TextBlock { Text = label, Foreground = Brush("TextDim"), VerticalAlignment = VerticalAlignment.Center });
        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        box.Children.Add(top);
        box.Children.Add(slider);
        if (leftLabel != null)
        {
            var ends = new DockPanel();
            var r = new TextBlock { Text = rightLabel, FontSize = 11, Foreground = Brush("TextFaint") };
            DockPanel.SetDock(r, Dock.Right);
            ends.Children.Add(r);
            ends.Children.Add(new TextBlock { Text = leftLabel, FontSize = 11, Foreground = Brush("TextFaint") });
            box.Children.Add(ends);
        }
        Children.Add(box);
        _sync.Add(() => { slider.Value = Math.Clamp(get(), min, max); value.Text = format(slider.Value); });
    }

    private void BuildCurves()
    {
        string[] names = ["All colours", "Red", "Green", "Blue"];
        Color[] colours = [Color.FromRgb(0xEE, 0xEE, 0xEE), Color.FromRgb(0xFF, 0x5A, 0x5F), Color.FromRgb(0x5C, 0xD6, 0x7A), Color.FromRgb(0x5A, 0x9B, 0xFF)];
        var channel = new ComboBox { Focusable = false, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var n in names) channel.Items.Add(n);
        channel.SelectedIndex = _curveChannel;
        Children.Add(channel);
        var editor = new CurveEditor { HorizontalAlignment = HorizontalAlignment.Left };
        Children.Add(new Border { Child = editor, BorderBrush = Brush("BorderBrush"), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left });

        IReadOnlyList<CurvePoint>? Points(CurvesAdjustment c) => _curveChannel switch { 1 => c.Red, 2 => c.Green, 3 => c.Blue, _ => c.Master };
        channel.SelectionChanged += (_, _) => { _curveChannel = channel.SelectedIndex; editor.SetPoints(Points(Cur<CurvesAdjustment>()), colours[_curveChannel]); };
        editor.Changed += pts =>
        {
            var c = Cur<CurvesAdjustment>();
            var list = pts.Count == 2 && pts[0] == new CurvePoint(0, 0) && pts[1] == new CurvePoint(1, 1) ? null : pts.ToArray();
            Set(_curveChannel switch { 1 => c with { Red = list }, 2 => c with { Green = list }, 3 => c with { Blue = list }, _ => c with { Master = list } });
        };
        _sync.Add(() => editor.SetPoints(Points(Cur<CurvesAdjustment>()), colours[_curveChannel]));
        Children.Add(new TextBlock
        {
            Text = "Drag a point · click the line to add one · drag a point out (or right-click it) to remove it",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFaint"), FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0),
        });
    }

    private void BuildColorBalance()
    {
        var tones = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        string[] names = ["Shadows", "Midtones", "Highlights"];
        var toggles = new List<ToggleButton>();
        for (int i = 0; i < 3; i++)
        {
            int t = i;
            var b = new ToggleButton { Content = names[i], Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 4, 0), Focusable = false, IsChecked = i == _tone };
            b.Click += (_, _) => { _tone = t; foreach (var o in toggles) o.IsChecked = o == b; Sync(); };
            toggles.Add(b);
            tones.Children.Add(b);
        }
        Children.Add(tones);

        static float Get(ColorBalanceAdjustment c, int tone, int ch) => (tone, ch) switch
        {
            (0, 0) => c.ShadowsR, (0, 1) => c.ShadowsG, (0, 2) => c.ShadowsB,
            (1, 0) => c.MidtonesR, (1, 1) => c.MidtonesG, (1, 2) => c.MidtonesB,
            (2, 0) => c.HighlightsR, (2, 1) => c.HighlightsG, _ => c.HighlightsB,
        };
        static ColorBalanceAdjustment With(ColorBalanceAdjustment c, int tone, int ch, float v) => (tone, ch) switch
        {
            (0, 0) => c with { ShadowsR = v }, (0, 1) => c with { ShadowsG = v }, (0, 2) => c with { ShadowsB = v },
            (1, 0) => c with { MidtonesR = v }, (1, 1) => c with { MidtonesG = v }, (1, 2) => c with { MidtonesB = v },
            (2, 0) => c with { HighlightsR = v }, (2, 1) => c with { HighlightsG = v }, _ => c with { HighlightsB = v },
        };
        (string L, string R)[] ends = [("Cyan", "Red"), ("Magenta", "Green"), ("Yellow", "Blue")];
        for (int ch = 0; ch < 3; ch++)
        {
            int c = ch;
            Slider(ends[c].L + " ↔ " + ends[c].R, -100, 100, 0, () => Get(Cur<ColorBalanceAdjustment>(), _tone, c) * 100,
                v => Set(With(Cur<ColorBalanceAdjustment>(), _tone, c, (float)v / 100)), "+0;-0;0", leftLabel: ends[c].L, rightLabel: ends[c].R);
        }
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
