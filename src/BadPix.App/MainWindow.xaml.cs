using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BadPix.App.Commands;
using BadPix.App.Docking;
using BadPix.Canvas;
using BadPix.Core;
using BadPix.Gpu;
using SelectionMode = BadPix.Core.SelectionMode;

namespace BadPix.App;

/// <summary>
/// The main window. It only assembles things: the canvas, the panels in the dock host, the tools, and the commands
/// (MainWindow.Commands.cs) that menus, the toolbar, the command palette and the keyboard are all built from.
/// What the commands do lives in the other partial files (Files, Selection) and in BadPix.Core / BadPix.Canvas.
/// </summary>
public partial class MainWindow : Window
{
    private readonly GpuDevice _gpu;
    private readonly CanvasRenderer _renderer;
    private readonly CanvasHost _host;
    private readonly CanvasController _canvas;
    private readonly CommandRegistry _commands = new();
    private readonly DockHost _dock;
    private readonly ColorPicker _picker = new();
    private readonly LayersPanel _layers = new();
    private readonly AdjustmentsPanel _adjustments = new();
    private readonly BrushesPanel _brushes = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Border _footerSlot = new();
    private readonly HistogramPanel _histogram = new();
    private NavigatorPanel? _navigator;
    // The navigator and histogram share one small readback, a moment after edits stop.
    private readonly System.Windows.Threading.DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CanvasFooter? _footer;
    private readonly PenDiagnosticsPanel _diagnostics = new();
    private readonly Dictionary<CanvasTool, RadioButton> _toolButtons = [];
    private readonly DispatcherTimer _diagTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _syncingUi;

    // diagnostics
    private InputSample? _lastSample;
    private readonly Queue<long> _sampleTimes = new();
    private float _peakPressure;

    public MainWindow(string? openPath)
    {
        InitializeComponent();
        if (Theme.TryParse(_settings.Accent, out var accent) && accent != Theme.Accent) Theme.Apply(accent);
        _gpu = GpuDevice.TryCreate(out var reason) ?? throw new InvalidOperationException("BadPIX needs Direct3D 11: " + reason);
        _renderer = new CanvasRenderer(_gpu);
        _host = new CanvasHost(_renderer);
        Icons.CursorFactory.Install();
        _canvas = new CanvasController(_host, _renderer, NewBlank(2560, 1440, false));
        _current = new OpenDocument(_canvas.Document) { StartBlank = true };
        _docs.Add(_current);
        _navigator = new NavigatorPanel(_canvas);
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); RefreshPreviews(); };
        _gpuText = _gpu.IsSoftware ? $"⚠ {_gpu.Description}: {reason}" : _gpu.Description;
        StatusGpu.Text = _gpuText;

        // Panels and the dock host around the canvas.
        // The middle: the canvas with its footer bar (made once the commands exist).
        var center = new DockPanel();
        DockPanel.SetDock(_tabs, Dock.Top);
        DockPanel.SetDock(_footerSlot, Dock.Bottom);
        center.Children.Add(_tabs);
        center.Children.Add(_footerSlot);
        center.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1D, 0x24)), Child = _host });
        _dock = new DockHost(this, center, PanelDefs(),
            LoadLayout(), e => OnKeyDown(this, e));
        DockSlot.Child = _dock;

        _canvas.Brush = BrushLibrary.All[0] with { Color = (20, 18, 24) };
        _brushes.ShowCurrent(_canvas.Brush.Name);
        _brushes.Picked += preset =>
        {
            _canvas.Brush = BrushLibrary.Apply(_canvas.Brush, preset);
            SyncOptionsFromBrush();
            _brushes.ShowCurrent(preset.Name);
            if (_canvas.Tool is not (CanvasTool.Brush or CanvasTool.Eraser)) SetTool(CanvasTool.Brush);
            else ToolName.Text = ToolList.For(_canvas.Tool).Name + " · " + preset.Name;
        };
        _picker.SetColor(Color.FromRgb(20, 18, 24), raise: false);
        SyncOptionsFromBrush();
        WireOptions();
        WireSelectionOptions();

        _picker.ColorChanged += c => _canvas.Brush = _canvas.Brush with { Color = (c.R, c.G, c.B) };
        _canvas.ColorPicked += c => _picker.SetColor(Color.FromRgb(c.R, c.G, c.B));
        _canvas.ViewChanged += UpdateStatus;
        _canvas.PointerMoved += UpdateStatus;
        _canvas.DocumentEdited += OnDocumentEdited;
        _canvas.Notice += ShowNotice;
        _canvas.DisplayChanged += UpdateDisplayStatus;
        ApplySettings();
        Theme.AccentChanged += () =>
        {
            DocumentGpu.HighlightColor = new System.Numerics.Vector4(Theme.Accent.R / 255f, Theme.Accent.G / 255f, Theme.Accent.B / 255f, 1);
            _layers.Refresh();
            _brushes.ShowCurrent(_canvas.Brush.Name);
            _host.Invalidate();
        };
        DocumentGpu.HighlightColor = new System.Numerics.Vector4(Theme.Accent.R / 255f, Theme.Accent.G / 255f, Theme.Accent.B / 255f, 1);
        // The monitor (and its colour profile) can change whenever the window moves or comes back.
        LocationChanged += (_, _) => _canvas.CheckDisplay();
        SizeChanged += (_, _) => _canvas.CheckDisplay();
        StateChanged += (_, _) => _canvas.CheckDisplay();
        Activated += (_, _) => _canvas.CheckDisplay();
        _canvas.LayersChanged += OnDocumentEdited;
        _layers.Attach(_canvas);
        _layers.Notice += ShowNotice;
        _adjustments.Attach(_canvas);
        _adjustments.AddRequested += AddAdjustmentLayer;
        _layers.AddAdjustmentRequested += AddAdjustmentLayer;
        _layers.ShowAdjustmentsRequested += () => _dock.Show("adjustments");
        _canvas.DocumentEdited += _layers.RefreshActiveThumbnail;
        WireFiles();
        _host.RawSample += OnRawSample;
        _diagTimer.Tick += (_, _) => UpdateDiagnostics();
        _diagTimer.Start();

        // Commands first, then everything built from them.
        RegisterCommands();
        var problems = _commands.LoadOverrides();
        BuildMenus();
        BuildCommandBar();
        _footerSlot.Child = _footer = new CanvasFooter(_canvas, _commands);
        BuildTools();
        SetTool(CanvasTool.Brush);
        PaletteButton.Click += (_, _) => ShowPalette();
        _dock.LayoutChanged += () => { };

        MinButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        StateChanged += (_, _) =>
        {
            MaxIcon.Id = WindowState == WindowState.Maximized ? "ui.restore" : "ui.maximise";
            MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximise";
        };
        HookMaximizedPadding();

        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        Deactivated += (_, _) => _canvas.TemporaryTool = null;
        Closing += OnClosing;
        Closing += (_, e) => { if (!e.Cancel) SaveLayout(); };
        Closed += (_, _) => { _canvas.Dispose(); _renderer.Dispose(); _gpu.Dispose(); _recovery.Dispose(); };
        Loaded += (_, _) =>
        {
            if (InputTrace.Enabled) HookInputTrace();
            if (problems.Count > 0) ShowNotice("Shortcut settings: " + string.Join("; ", problems));
            foreach (var (key, ids) in _commands.Clashes()) ShowNotice($"Shortcut {key} is used by {string.Join(" and ", ids)}: only the first works.");
            OfferRecovery();
            if (openPath != null) OpenFile(openPath);
            OnDocumentEdited();
            _canvas.CheckDisplay(force: true);
            ApplySettings();   // again now the canvas window exists (WinTab needs it)
        };
    }

    // ------------------------------------------------------------------ panels & layout

    private IEnumerable<PanelDef> PanelDefs() =>
    [
        new("colour", "Colour", _picker, DockZone.Right),
        new("brushes", "Brushes", _brushes, DockZone.Left),
        new("navigator", "Navigator", _navigator!, DockZone.Left),
        new("histogram", "Histogram", _histogram, DockZone.Left, HomeWith: "navigator"),
        new("adjustments", "Adjustments", _adjustments, DockZone.Right, HomeWith: "colour"),
        new("layers", "Layers", _layers, DockZone.Right),
        new("pen", "Pen diagnostics", _diagnostics, DockZone.Right, HomeOwnGroup: false),
    ];

    /// <summary>The arrangement BadPIX starts with (and goes back to with Window › Reset layout).</summary>
    private static DockLayout DefaultLayout() => new()
    {
        RightWidth = 300,
        LeftWidth = 270,
        Left =
        [
            new DockGroup { Panels = ["brushes"], Selected = "brushes", Size = 1.6 },
            new DockGroup { Panels = ["navigator", "histogram"], Selected = "navigator", Size = 1 },
        ],
        Right =
        [
            new DockGroup { Panels = ["colour", "adjustments"], Selected = "colour", Size = 1.15 },
            new DockGroup { Panels = ["layers", "pen"], Selected = "layers", Size = 1 },
        ],
    };

    private static DockLayout LoadLayout()
    {
        try
        {
            if (File.Exists(DockLayout.DefaultPath) && DockLayout.FromJson(File.ReadAllText(DockLayout.DefaultPath)) is { } saved) return saved;
        }
        catch (IOException) { /* unreadable: start fresh */ }
        return DefaultLayout();
    }

    private void SaveLayout()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DockLayout.DefaultPath)!);
            File.WriteAllText(DockLayout.DefaultPath, _dock.Layout.ToJson());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not worth bothering anyone on exit */ }
    }

    // ------------------------------------------------------------------ tools

    /// <summary>The tool column, built from <see cref="ToolList"/>: one button per tool, or per family (<see cref="ToolList.Slots"/>).</summary>
    private void BuildTools()
    {
        ToolsColumn.Children.Clear();
        _toolButtons.Clear();
        _slotOf.Clear();
        foreach (var slot in ToolList.Slots())
        {
            if (slot[0].GroupStart) ToolsColumn.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderBrush"), Margin = new Thickness(4, 4, 4, 10) });
            var icon = new Icons.Icon(slot[0].Icon, 20);
            var face = new Grid { Width = 40, Height = 40 };
            face.Children.Add(new Border { Child = icon, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            if (slot.Count > 1)   // the little corner mark: "there's more here"
                face.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M0,5 L5,5 L5,0 Z"), Fill = (Brush)FindResource("TextFaint"),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 5, 5),
                });
            var b = new RadioButton { Style = (Style)FindResource("ToolButton"), Content = face, GroupName = "Tools" };
            var state = new ToolSlot(slot, icon, b) { Shown = slot[0] };
            foreach (var t in slot) { _toolButtons[t.Tool] = b; _slotOf[t.Tool] = state; }
            ShowInSlot(state, slot[0]);
            b.Checked += (_, _) => SetTool(state.Shown.Tool);
            if (slot.Count > 1) WireFamilyMenu(state);
            ToolsColumn.Children.Add(b);
        }
    }

    private sealed class ToolSlot(IReadOnlyList<ToolDef> members, Icons.Icon icon, RadioButton button)
    {
        public IReadOnlyList<ToolDef> Members { get; } = members;
        public Icons.Icon Icon { get; } = icon;
        public RadioButton Button { get; } = button;
        public required ToolDef Shown { get; set; }
    }

    private readonly Dictionary<CanvasTool, ToolSlot> _slotOf = [];

    private void ShowInSlot(ToolSlot s, ToolDef t)
    {
        s.Shown = t;
        s.Icon.Id = t.Icon;
        var key = _commands.Contains("tool." + t.Id) && _commands["tool." + t.Id].GestureText is { Length: > 0 } g ? g : t.Key ?? "";
        s.Button.ToolTip = (key.Length > 0 ? $"{t.Name} ({key})" : t.Name) + "\n" + t.Hint +
            (s.Members.Count > 1 ? $"\nPress and hold (or right-click) for {string.Join(", ", s.Members.Where(m => m != t).Select(m => m.Name.ToLowerInvariant()))}" : "");
    }

    /// <summary>Press and hold (or right-click) a family's button: a menu of its tools.</summary>
    private void WireFamilyMenu(ToolSlot s)
    {
        var hold = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        void Open()
        {
            hold.Stop();
            var menu = new ContextMenu { PlacementTarget = s.Button, Placement = System.Windows.Controls.Primitives.PlacementMode.Right };
            foreach (var t in s.Members)
            {
                var mi = new MenuItem { Header = t.Name, InputGestureText = t.Key ?? "", Icon = new Icons.Icon(t.Icon, 16), FontWeight = t == s.Shown ? FontWeights.SemiBold : FontWeights.Normal };
                mi.Click += (_, _) => SetTool(t.Tool);
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        }
        hold.Tick += (_, _) => { Open(); s.Button.ReleaseMouseCapture(); };
        s.Button.PreviewMouseLeftButtonDown += (_, _) => hold.Start();
        s.Button.PreviewMouseLeftButtonUp += (_, _) => hold.Stop();
        s.Button.MouseLeave += (_, _) => hold.Stop();
        s.Button.PreviewMouseRightButtonUp += (_, e) => { Open(); e.Handled = true; };
    }

    /// <summary>Switches tool: the button, the canvas and the options bar follow.</summary>
    private void SetTool(CanvasTool tool)
    {
        var def = ToolList.For(tool);
        _canvas.CancelSelectionDrag();
        _canvas.CancelCrop();
        _canvas.Tool = tool;
        if (_slotOf.TryGetValue(tool, out var slot) && slot.Shown != def) ShowInSlot(slot, def);   // a family's button shows the tool in use
        if (_toolButtons.TryGetValue(tool, out var b) && b.IsChecked != true) b.IsChecked = true;
        ToolName.Text = tool is CanvasTool.Brush or CanvasTool.Eraser ? def.Name + " · " + _canvas.Brush.Name : def.Name;
        BrushOptions.Visibility = def.Options == ToolOptions.Brush ? Visibility.Visible : Visibility.Collapsed;
        SelectOptions.Visibility = def.Options is ToolOptions.Selection or ToolOptions.Wand ? Visibility.Visible : Visibility.Collapsed;
        WandOptions.Visibility = def.Options == ToolOptions.Wand ? Visibility.Visible : Visibility.Collapsed;
        MoveOptions.Visibility = def.Options == ToolOptions.Move ? Visibility.Visible : Visibility.Collapsed;
        ToolHint.Text = def.Hint;
        ToolHint.Visibility = def.Options == ToolOptions.Brush ? Visibility.Collapsed : Visibility.Visible;
        _host.Invalidate();
    }

    /// <summary>A family key (M, L) pressed again switches to the next tool with the same key.</summary>
    private void CycleTools(string key)
    {
        var family = ToolList.All.Where(d => d.Key == key).ToList();
        int i = family.FindIndex(d => d.Tool == _canvas.Tool);
        SetTool(family[(i + 1) % family.Count].Tool);
    }

    // ------------------------------------------------------------------ tool options

    private const float SizeMin = BrushSettings.MinSize, SizeMax = BrushSettings.MaxSize;
    private static double SizeToSlider(float size) => Math.Log(size / SizeMin) / Math.Log(SizeMax / SizeMin);
    private static float SliderToSize(double v) => (float)Math.Round(SizeMin * Math.Pow(SizeMax / SizeMin, v), v < 0.5 ? 1 : 0);

    private void WireOptions()
    {
        SizeSlider.ValueChanged += (_, e) => Option(b => b with { Size = SliderToSize(e.NewValue) });
        OpacitySlider.ValueChanged += (_, e) => Option(b => b with { Opacity = (float)e.NewValue / 100 });
        FlowSlider.ValueChanged += (_, e) => Option(b => b with { Flow = (float)e.NewValue / 100 });
        HardnessSlider.ValueChanged += (_, e) => Option(b => b with { Hardness = (float)e.NewValue / 100 });
        SmoothingSlider.ValueChanged += (_, e) => Option(b => b with { Smoothing = (float)e.NewValue / 100 });
        PressureSizeBox.Click += (_, _) => Option(b => b with { PressureSize = PressureSizeBox.IsChecked == true });
        PressureFlowBox.Click += (_, _) => Option(b => b with { PressureFlow = PressureFlowBox.IsChecked == true });
    }

    private void Option(Func<BrushSettings, BrushSettings> change)
    {
        if (_syncingUi) return;
        _canvas.Brush = change(_canvas.Brush);
        SyncOptionsFromBrush();
        _host.Invalidate();
    }

    private void SyncOptionsFromBrush()
    {
        _syncingUi = true;
        var b = _canvas.Brush;
        SizeSlider.Value = SizeToSlider(b.Size);
        OpacitySlider.Value = b.Opacity * 100;
        FlowSlider.Value = b.Flow * 100;
        HardnessSlider.Value = b.Hardness * 100;
        SmoothingSlider.Value = b.Smoothing * 100;
        PressureSizeBox.IsChecked = b.PressureSize;
        PressureFlowBox.IsChecked = b.PressureFlow;
        SizeText.Text = b.Size < 10 ? $"{b.Size:0.#} px" : $"{b.Size:0} px";
        OpacityText.Text = $"{b.Opacity * 100:0} %";
        FlowText.Text = $"{b.Flow * 100:0} %";
        HardnessText.Text = $"{b.Hardness * 100:0} %";
        SmoothingText.Text = b.Smoothing <= 0 ? "off" : $"{b.Smoothing * 100:0} %";
        _syncingUi = false;
    }

    private void SelMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_canvas == null) return;
        _canvas.DefaultSelectionMode = sender == ModeAdd ? SelectionMode.Add : sender == ModeSubtract ? SelectionMode.Subtract
            : sender == ModeIntersect ? SelectionMode.Intersect : SelectionMode.Replace;
    }

    private void WireSelectionOptions()
    {
        ToleranceSlider.ValueChanged += (_, e) => { _canvas.WandTolerance = (int)e.NewValue; ToleranceText.Text = $"{(int)e.NewValue}"; };
        ContiguousBox.Click += (_, _) => _canvas.WandContiguous = ContiguousBox.IsChecked == true;
        MergedBox.Click += (_, _) => _canvas.WandSampleMerged = MergedBox.IsChecked == true;
        AutoSelectBox.Click += (_, _) =>
        {
            _canvas.AutoSelectLayer = _settings.PickLayerByClicking = AutoSelectBox.IsChecked == true;
            _settings.Save();
        };
        MoveTransformButton.Click += (_, _) => _commands.Run("edit.transform");
    }

    // ------------------------------------------------------------------ keyboard

    /// <summary>
    /// Held keys pick temporary tools (Space = hand, R = rotate, Alt = pick colour while painting); every other key goes
    /// to the command registry. Text boxes keep their keys.
    /// </summary>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control);

        if (key == Key.Space && !ctrl) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Hand; e.Handled = true; return; }
        if (key == Key.R && mods == ModifierKeys.None) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Rotate; e.Handled = true; return; }
        if (key is Key.LeftAlt or Key.RightAlt)
        {
            // Alt picks colours while painting; with a selection tool it means "subtract", so leave the tool alone.
            // During free transform it's a modifier ("from the centre"), not a tool.
            if (!e.IsRepeat && _canvas.Tool is CanvasTool.Brush or CanvasTool.Eraser && !_canvas.TransformActive) _canvas.TemporaryTool = CanvasTool.Eyedropper;
            e.Handled = true;
            return;
        }
        if (_commands.Match(key, mods) is { } c)
        {
            c.Execute();
            e.Handled = true;
            CommandUi.RefreshToolbar(CommandBar);
        }
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Space or Key.R or Key.LeftAlt or Key.RightAlt)
        {
            _canvas.TemporaryTool = null;
            e.Handled = true; // stops Alt from opening the menu after picking a colour
        }
    }

    // ------------------------------------------------------------------ status & diagnostics

    private string _gpuText = "";

    /// <summary>One small copy of the picture for the navigator and the histogram.</summary>
    private void RefreshPreviews()
    {
        if (!_dock.Layout.IsVisible("navigator") && !_dock.Layout.IsVisible("histogram")) return;
        var (px, w, h) = _canvas.ReadPreview(512);
        _navigator?.SetPicture(px, w, h);
        _histogram.SetPicture(px);
    }

    /// <summary>Puts the saved settings into the canvas and the options bar.</summary>
    private void ApplySettings()
    {
        if (_canvas.ColorManageDisplay != _settings.ColorManageDisplay) _canvas.ColorManageDisplay = _settings.ColorManageDisplay;
        _canvas.AutoSelectLayer = _settings.PickLayerByClicking;
        AutoSelectBox.IsChecked = _settings.PickLayerByClicking;
        _canvas.PressureGamma = _settings.PressureGamma;
        if (Environment.GetEnvironmentVariable("BADPIX_AUTOSAVE_SECONDS") == null)
            _autosaveTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_settings.AutosaveMinutes, 1, 60));
        foreach (var d in _docs) d.Doc.History.BudgetBytes = UndoBudget;
        bool wantTab = _settings.PenInput == "wintab";
        if (wantTab != (_host.PenBackend == InputBackend.WinTab) && _host.IsLoaded)
        {
            if (wantTab) UseWinTab(); else _host.UseWinTab(false);
            if (wantTab && _host.PenBackend != InputBackend.WinTab) { _settings.PenInput = "ink"; _settings.Save(); }
        }
    }

    private long UndoBudget => Math.Clamp(_settings.UndoMegabytes, 128, 65536) * 1024L * 1024;

    private void ShowSettings()
    {
        var w = new SettingsWindow(this, _settings, _commands, id => _commands.Run(id));
        w.Changed += ApplySettings;
        w.ShowDialog();
    }

    /// <summary>GPU and screen colour in the status bar (right).</summary>
    private void UpdateDisplayStatus()
    {
        var p = _canvas.DisplayProfile;
        string screen = !_canvas.ColorManageDisplay ? "screen colours: not corrected" : p.IsSrgb ? "screen: sRGB" : "screen: " + p.Name;
        StatusGpu.Text = $"{_gpuText} · {screen}";
        StatusGpu.ToolTip = _canvas.ColorManageDisplay
            ? $"The picture's colours are converted to this monitor's colour profile ({p.Name}). View › Colour-correct the screen switches it off."
            : "Colours are sent to the monitor as stored. View › Colour-correct the screen switches correction on.";
    }

    private void OnDocumentEdited()
    {
        var doc = _canvas.Document;
        bool dirty = _current.IsDirty;
        _tabs.Show(_docs, _current);
        Title = $"{(dirty ? "● " : "")}{doc.Title} — BadPIX";   // still used by the taskbar and Alt+Tab
        TitleText.Text = $"{(dirty ? "● " : "")}{doc.Title}";
        int layerCount = doc.AllLayers().Count(l => !l.IsGroup);   // pixel and adjustment layers (groups are folders)
        StatusDoc.Text = $"{layerCount} layer{(layerCount == 1 ? "" : "s")}" +   // size, depth and profile are in the bar under the canvas
                         (doc.EditMask ? $" · painting the mask of \"{doc.ActiveLayer.Name}\"" : "");
        _footer?.Update();
        _previewTimer.Stop();
        _previewTimer.Start();
        if (_canvas.Brush.Color is var c) _picker.AddRecent(Color.FromRgb(c.R, c.G, c.B));
        CommandUi.RefreshToolbar(CommandBar);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var v = _canvas.View;
        double deg = v.Angle * 180 / Math.PI;
        StatusZoom.Text = (Math.Abs(deg) > 0.05 ? $"turned {deg:0.#}°" : "") + (v.Mirror ? (Math.Abs(deg) > 0.05 ? " · " : "") + "mirrored" : "");
        _footer?.Update();
        _navigator?.UpdateView();
        StatusPos.Text = _canvas.PointerDoc is { } p ? $"{Math.Floor(p.X):0}, {Math.Floor(p.Y):0}" : "";
    }

    private void OnRawSample(InputSample s)
    {
        if (s.Backend == InputBackend.Mouse) return; // diagnostics are about the pen
        _lastSample = s;
        _sampleTimes.Enqueue(s.TimestampTicks);
        if (s.Pressure > _peakPressure && s.HasPressure) _peakPressure = s.Pressure;
    }

    private void UpdateDiagnostics()
    {
        if (!_dock.Layout.IsVisible("pen")) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), window = System.Diagnostics.Stopwatch.Frequency;
        while (_sampleTimes.Count > 0 && now - _sampleTimes.Peek() > window) _sampleTimes.Dequeue();
        _diagnostics.Set("Samples / s", _sampleTimes.Count > 0 ? $"{_sampleTimes.Count}" : "—");
        _diagnostics.Set("WinTab", _host.WinTabStatus);
        var lat = _host.InputToPresent;
        if (lat.Frames > 0) _diagnostics.Set("Pen → screen", $"{lat.Average:0.0} ms avg · {lat.Worst:0.0} worst");
        _diagnostics.Set("Frame", _host.LastFrameMs > 0 ? $"{_host.LastFrameMs:0.0} ms" : "—");
        _diagnostics.Set("Stroke commit", _canvas.LastCommitMs > 0 ? $"{_canvas.LastCommitMs:0.0} ms" : "—");
        _diagnostics.Set("GPU tiles", $"{_canvas.GpuTilesInUse} / {DocumentGpu.MaxSlots}");
        if (_lastSample is { } s) _diagnostics.ShowSample(s, _peakPressure);
    }

    private void ShowNotice(string text) => StatusMessage.Text = text;

    /// <summary>Applies an edit; when nothing happened, says why (if given).</summary>
    /// <summary>A new adjustment layer above the active one, with the Adjustments panel brought forward to set it up.</summary>
    private void AddAdjustmentLayer(Adjustment a)
    {
        Run(LayerOps.AddAdjustment(_canvas.Document, a));
        _dock.Show("adjustments");
    }

    private void Run(HistoryStep? step, string? whyNot = null)
    {
        if (!_canvas.Apply(step) && whyNot != null) ShowNotice(whyNot);
    }

    private void HookInputTrace()
    {
        // Same trace for the main window's own messages (menus, panels live here).
        var src = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
        src.AddHook((nint h, int msg, nint wp, nint lp, ref bool handled) =>
        {
            if (InputTrace.Interesting(msg))
                InputTrace.Write("window", $"{InputTrace.Name(msg)} {(msg is >= 0x0245 and <= 0x024C ? InputTrace.Pointer(wp) : $"lp={lp:X}")}");
            return 0;
        });
        PreviewMouseDown += (_, e) => InputTrace.Write("wpf", $"PreviewMouseDown {e.ChangedButton} on {e.OriginalSource.GetType().Name} stylus={e.StylusDevice != null} wpfCapture={Mouse.Captured?.GetType().Name ?? "none"}");
        StatusMessage.Text = "Input trace on: " + InputTrace.LogPath;
    }
}
