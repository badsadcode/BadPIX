using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BadPix.Canvas;
using BadPix.Core;
using BadPix.Gpu;
using BadPix.Imaging;
using Microsoft.Win32;
using SelectionMode = BadPix.Core.SelectionMode;

namespace BadPix.App;

public partial class MainWindow : Window
{
    private readonly GpuDevice _gpu;
    private readonly CanvasRenderer _renderer;
    private readonly CanvasHost _host;
    private readonly CanvasController _canvas;
    private readonly DispatcherTimer _diagTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private long _savedRevision;
    private bool _syncingUi;

    // diagnostics
    private InputSample? _lastSample;
    private readonly Queue<long> _sampleTimes = new();
    private float _peakPressure;

    public MainWindow(string? openPath)
    {
        InitializeComponent();
        _gpu = GpuDevice.TryCreate(out var reason) ?? throw new InvalidOperationException("BadPIX needs Direct3D 11: " + reason);
        _renderer = new CanvasRenderer(_gpu);
        _host = new CanvasHost(_renderer);
        CanvasSlot.Child = _host;
        _canvas = new CanvasController(_host, _renderer, Document.CreateBlank(2560, 1440, (255, 255, 255)));
        StatusGpu.Text = _gpu.IsSoftware ? $"⚠ {_gpu.Description}: {reason}" : _gpu.Description;

        _canvas.Brush = new BrushSettings { Size = 24, Opacity = 1, Flow = 1, Hardness = 0.8f, Color = (20, 18, 24) };
        Picker.SetColor(Color.FromRgb(20, 18, 24), raise: false);
        SyncOptionsFromBrush();
        WireOptions();
        WireSelectionOptions();

        Picker.ColorChanged += c => _canvas.Brush = _canvas.Brush with { Color = (c.R, c.G, c.B) };
        _canvas.ColorPicked += c => Picker.SetColor(Color.FromRgb(c.R, c.G, c.B));
        _canvas.ViewChanged += UpdateStatus;
        _canvas.PointerMoved += UpdateStatus;
        _canvas.DocumentEdited += OnDocumentEdited;
        _canvas.Notice += ShowNotice;
        _canvas.LayersChanged += OnDocumentEdited;
        Layers.Attach(_canvas);
        Layers.Notice += ShowNotice;
        _canvas.DocumentEdited += Layers.RefreshActiveThumbnail;
        WireFiles();
        _host.RawSample += OnRawSample;
        _diagTimer.Tick += (_, _) => UpdateDiagnostics();
        _diagTimer.Start();

        MinButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        StateChanged += (_, _) =>
        {
            MaxIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximise";
        };
        HookMaximizedPadding();

        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        Deactivated += (_, _) => _canvas.TemporaryTool = null;
        Closing += OnClosing;
        Closed += (_, _) => { _canvas.Dispose(); _renderer.Dispose(); _gpu.Dispose(); _recovery.Dispose(); };
        Loaded += (_, _) =>
        {
            if (InputTrace.Enabled)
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
                PreviewStylusDown += (_, e) => InputTrace.Write("wpf", $"PreviewStylusDown on {e.OriginalSource.GetType().Name}");
                StatusMessage.Text = "Input trace on: " + InputTrace.LogPath;
            }
            OfferRecovery();
            if (openPath != null && !_recovering) OpenFile(openPath);
            OnDocumentEdited();
        };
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

    private void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (_canvas == null) return;
        _canvas.CancelSelectionDrag();
        _canvas.CancelCrop();
        (CanvasTool tool, string name) = sender switch
        {
            _ when sender == EraserTool => (CanvasTool.Eraser, "Eraser"),
            _ when sender == PickTool => (CanvasTool.Eyedropper, "Pick colour"),
            _ when sender == HandTool => (CanvasTool.Hand, "Hand"),
            _ when sender == RotateTool => (CanvasTool.Rotate, "Rotate view"),
            _ when sender == RectSelTool => (CanvasTool.SelectRect, "Rectangle"),
            _ when sender == EllipseSelTool => (CanvasTool.SelectEllipse, "Ellipse"),
            _ when sender == LassoTool => (CanvasTool.Lasso, "Lasso"),
            _ when sender == PolyLassoTool => (CanvasTool.PolygonLasso, "Polygon lasso"),
            _ when sender == WandTool => (CanvasTool.MagicWand, "Magic wand"),
            _ when sender == MoveTool => (CanvasTool.Move, "Move"),
            _ when sender == CropTool => (CanvasTool.Crop, "Crop"),
            _ => (CanvasTool.Brush, "Brush"),
        };
        _canvas.Tool = tool;
        ToolName.Text = name;
        SelectToolName.Text = name;
        bool selecting = tool is CanvasTool.SelectRect or CanvasTool.SelectEllipse or CanvasTool.Lasso or CanvasTool.PolygonLasso or CanvasTool.MagicWand;
        bool other = tool is CanvasTool.Move or CanvasTool.Crop;
        SelectOptions.Visibility = selecting || other ? Visibility.Visible : Visibility.Collapsed;
        BrushOptions.Visibility = selecting || other ? Visibility.Collapsed : Visibility.Visible;
        foreach (var m in new FrameworkElement[] { ModeReplace, ModeAdd, ModeSubtract, ModeIntersect, SelModeLabel })
            m.Visibility = other ? Visibility.Collapsed : Visibility.Visible;
        WandOptions.Visibility = tool == CanvasTool.MagicWand ? Visibility.Visible : Visibility.Collapsed;
        SelectHint.Text = tool switch
        {
            CanvasTool.PolygonLasso => "Click corners · click the first one or Enter to close · Backspace: undo a point · Esc: cancel",
            CanvasTool.MagicWand => "Click a colour · Shift adds, Alt subtracts",
            CanvasTool.Move => "Drag to move the layer (with a selection: the selected pixels) · arrow keys nudge, Shift+arrow 10 px · Ctrl+T free transform",
            CanvasTool.Crop => "Drag the part to keep · Enter crops · Esc cancels",
            _ => "Shift adds, Alt subtracts, Shift+Alt intersects · a click without dragging deselects",
        };
        _host.Invalidate();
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
    }

    /// <summary>Pressing a tool's key again switches between its variants (M: rectangle/ellipse, L: lasso/polygon).</summary>
    private void CycleTool(RadioButton a, RadioButton b) => SelectTool(a.IsChecked == true ? b : a);

    private void SelectTool(RadioButton b) => b.IsChecked = true;

    // ------------------------------------------------------------------ keyboard

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return; // typing a hex colour
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift), alt = mods.HasFlag(ModifierKeys.Alt);

        // Held keys: temporary tools.
        if (key == Key.Space && !ctrl) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Hand; e.Handled = true; return; }
        if (key == Key.R && !ctrl) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Rotate; e.Handled = true; return; }
        if (key is Key.LeftAlt or Key.RightAlt)
        {
            // Alt picks colours while painting; with a selection tool it means "subtract", so leave the tool alone.
            if (!e.IsRepeat && _canvas.Tool is CanvasTool.Brush or CanvasTool.Eraser) _canvas.TemporaryTool = CanvasTool.Eyedropper;
            e.Handled = true;
            return;
        }

        e.Handled = true;
        switch (key)
        {
            case Key.Z when ctrl && shift: case Key.Y when ctrl: _canvas.Redo(); break;
            case Key.Z when ctrl: _canvas.Undo(); break;
            case Key.N when ctrl && !shift: New_Click(this, e); break;
            case Key.O when ctrl: Open_Click(this, e); break;
            case Key.E when ctrl && shift: Export_Click(this, e); break;
            case Key.S when ctrl && shift: SaveAs_Click(this, e); break;
            case Key.S when ctrl: Save_Click(this, e); break;
            case Key.N when ctrl && shift: _canvas.Apply(LayerOps.Add(_canvas.Document)); break;
            case Key.J when ctrl: _canvas.Apply(LayerOps.Duplicate(_canvas.Document)); break;
            case Key.E when ctrl: LayerMerge_Click(this, e); break;
            case Key.G when ctrl && shift: LayerUngroup_Click(this, e); break;
            case Key.G when ctrl: LayerGroup_Click(this, e); break;
            case Key.OemCloseBrackets when ctrl: _canvas.Apply(LayerOps.Move(_canvas.Document, +1)); break;
            case Key.OemOpenBrackets when ctrl: _canvas.Apply(LayerOps.Move(_canvas.Document, -1)); break;
            case Key.OemCloseBrackets when alt: _canvas.SelectRelative(+1); break;
            case Key.OemOpenBrackets when alt: _canvas.SelectRelative(-1); break;
            case Key.D0 or Key.NumPad0 when ctrl: _canvas.Fit(); break;
            case Key.D1 or Key.NumPad1 when ctrl: _canvas.ActualPixels(); break;
            case Key.OemPlus or Key.Add when ctrl: _canvas.ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract when ctrl: _canvas.ZoomBy(0.8); break;
            case Key.A when ctrl: Run(LayerOps.Select(_canvas.Document, Selection.All(_canvas.Document.Width, _canvas.Document.Height), "Select all")); break;
            case Key.D when ctrl: Run(LayerOps.Select(_canvas.Document, null, "Deselect")); break;
            case Key.I when ctrl && shift: SelectInvert_Click(this, e); break;
            case Key.F6 when shift: Feather_Click(this, e); break;
            case Key.C when ctrl && shift: CopyMerged_Click(this, e); break;
            case Key.C when ctrl: Copy_Click(this, e); break;
            case Key.X when ctrl: Cut_Click(this, e); break;
            case Key.V when ctrl: Paste_Click(this, e); break;
            case Key.Delete: DeleteSel_Click(this, e); break;
            case Key.Back when alt: Fill_Click(this, e); break;
            case Key.Back when _canvas.PolygonInProgress: _canvas.UndoPolygonPoint(); break;
            case Key.Enter when _canvas.PolygonInProgress: _canvas.FinishPolygon(); break;
            case Key.Enter when _canvas.TransformActive: _canvas.ApplyTransform(); break;
            case Key.Enter when _canvas.CropPending: _canvas.ApplyCrop(); break;
            case Key.T when ctrl: _canvas.BeginTransform(); break;
            case Key.C when ctrl && alt: CanvasSize_Click(this, e); break;
            case Key.I when ctrl && alt: ImageSize_Click(this, e); break;
            case Key.Left or Key.Right or Key.Up or Key.Down when _canvas.Tool == CanvasTool.Move && !ctrl:
            {
                int step = shift ? 10 : 1;
                _canvas.Nudge(key == Key.Left ? -step : key == Key.Right ? step : 0, key == Key.Up ? -step : key == Key.Down ? step : 0);
                break;
            }
            case Key.V when !ctrl: SelectTool(MoveTool); break;
            case Key.C when !ctrl && !alt: SelectTool(CropTool); break;
            case Key.M when shift: _canvas.ToggleMirror(); break;
            case Key.M: CycleTool(RectSelTool, EllipseSelTool); break;
            case Key.L: CycleTool(LassoTool, PolyLassoTool); break;
            case Key.W: SelectTool(WandTool); break;
            case Key.B: SelectTool(BrushTool); break;
            case Key.E: SelectTool(EraserTool); break;
            case Key.I: SelectTool(PickTool); break;
            case Key.H: SelectTool(HandTool); break;
            case Key.D4 or Key.NumPad4: _canvas.RotateBy(-15); break;
            case Key.D6 or Key.NumPad6: _canvas.RotateBy(15); break;
            case Key.D5 or Key.NumPad5: _canvas.ResetRotation(); break;
            case Key.OemOpenBrackets when shift: Option(b => b with { Hardness = Math.Max(0, b.Hardness - 0.1f) }); break;
            case Key.OemCloseBrackets when shift: Option(b => b with { Hardness = Math.Min(1, b.Hardness + 0.1f) }); break;
            case Key.OemOpenBrackets: Option(b => b with { Size = Math.Max(SizeMin, MathF.Round(b.Size / 1.15f, 1)) }); break;
            case Key.OemCloseBrackets: Option(b => b with { Size = Math.Min(SizeMax, MathF.Round(b.Size * 1.15f + 0.5f, 1)) }); break;
            case Key.Escape: _canvas.CancelStroke(); _canvas.CancelSelectionDrag(); _canvas.CancelTransform(); _canvas.CancelCrop(); break;
            default: e.Handled = false; break;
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

    private void OnDocumentEdited()
    {
        var doc = _canvas.Document;
        bool dirty = doc.History.Revision != _savedRevision;
        Title = $"{(dirty ? "● " : "")}{doc.Title} — BadPIX";   // still used by the taskbar and Alt+Tab
        TitleText.Text = $"{(dirty ? "● " : "")}{doc.Title}";
        int layerCount = doc.RasterLayers().Count();
        StatusDoc.Text = $"{doc.Width} × {doc.Height} px · 8-bit RGBA · {layerCount} layer{(layerCount == 1 ? "" : "s")}" +
                         (doc.EditMask ? $" · painting the mask of \"{doc.ActiveLayer.Name}\"" : "");
        UndoItem.Header = doc.History.UndoLabel is { } u ? $"_Undo {u}" : "_Undo";
        RedoItem.Header = doc.History.RedoLabel is { } r ? $"_Redo {r}" : "_Redo";
        UndoItem.IsEnabled = doc.History.CanUndo;
        RedoItem.IsEnabled = doc.History.CanRedo;
        if (_canvas.Brush.Color is var c) Picker.AddRecent(Color.FromRgb(c.R, c.G, c.B));
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var v = _canvas.View;
        double deg = v.Angle * 180 / Math.PI;
        StatusZoom.Text = $"{v.Zoom * 100:0.#} %" + (Math.Abs(deg) > 0.05 ? $" · {deg:0.#}°" : "") + (v.Mirror ? " · mirrored" : "");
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
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), window = System.Diagnostics.Stopwatch.Frequency;
        while (_sampleTimes.Count > 0 && now - _sampleTimes.Peek() > window) _sampleTimes.Dequeue();
        DiagRate.Text = _sampleTimes.Count > 0 ? $"{_sampleTimes.Count}" : "—";
        DiagWinTab.Text = _host.WinTabStatus;
        var lat = _host.InputToPresent;
        if (lat.Frames > 0) DiagLatency.Text = $"{lat.Average:0.0} ms avg · {lat.Worst:0.0} worst";
        DiagFrame.Text = _host.LastFrameMs > 0 ? $"{_host.LastFrameMs:0.0} ms" : "—";
        DiagCommit.Text = _canvas.LastCommitMs > 0 ? $"{_canvas.LastCommitMs:0.0} ms" : "—";
        if (_lastSample is not { } s) return;
        DiagInput.Text = $"{s.Backend switch { InputBackend.WindowsInk => "Windows Ink", InputBackend.WinTab => "WinTab", _ => s.Backend.ToString() }} · {s.Kind}";
        var caps = new List<string>();
        if (s.Caps.HasFlag(InputCaps.Pressure)) caps.Add("pressure");
        if (s.Caps.HasFlag(InputCaps.Tilt)) caps.Add("tilt");
        if (s.Caps.HasFlag(InputCaps.Rotation)) caps.Add("rotation");
        if (s.Caps.HasFlag(InputCaps.Hover)) caps.Add("hover");
        DiagCaps.Text = caps.Count > 0 ? string.Join(", ", caps) : "position only";
        DiagPressure.Text = s.HasPressure ? $"{s.Pressure:0.000}" : "n/a";
        DiagPressureBar.Width = s.HasPressure ? 90 * s.Pressure : 0;
        DiagPeak.Text = _peakPressure > 0 ? $"{_peakPressure:0.000}" : "—";
        DiagTilt.Text = s.Caps.HasFlag(InputCaps.Tilt) ? $"{s.TiltX:0}° / {s.TiltY:0}°" : "not reported";
        DiagRotation.Text = s.Caps.HasFlag(InputCaps.Rotation) ? $"{s.Rotation:0}°" : "not reported";
    }

    // ------------------------------------------------------------------ menu handlers

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void LayerNew_Click(object sender, RoutedEventArgs e) => _canvas.Apply(LayerOps.Add(_canvas.Document));
    private void LayerDuplicate_Click(object sender, RoutedEventArgs e) => _canvas.Apply(LayerOps.Duplicate(_canvas.Document));
    private void LayerDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.Delete(_canvas.Document))) ShowNotice("An image always keeps at least one layer.");
    }
    private void LayerMerge_Click(object sender, RoutedEventArgs e)
    {
        if (!LayerOps.CanMergeDown(_canvas.Document, out var why)) { ShowNotice(why); return; }
        _canvas.Apply(LayerOps.MergeDown(_canvas.Document));
    }
    private void LayerNewGroup_Click(object sender, RoutedEventArgs e) => _canvas.Apply(LayerOps.AddGroup(_canvas.Document));
    private void LayerGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.GroupActive(_canvas.Document))) ShowNotice($"Groups can be nested up to {Document.MaxDepth} deep.");
    }
    private void LayerUngroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.Ungroup(_canvas.Document))) ShowNotice("Select a group to ungroup it.");
    }
    private void MaskAdd_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.AddMask(_canvas.Document))) ShowNotice("This layer already has a mask.");
        else ShowNotice("Painting the mask now: black hides, white shows. Click the layer's picture to paint pixels again.");
    }
    private void MaskToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.ToggleMaskEnabled(_canvas.Document))) ShowNotice("This layer has no mask.");
    }
    private void MaskApply_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.ApplyMask(_canvas.Document)))
            ShowNotice(_canvas.Document.ActiveLayer.IsGroup ? "A group's mask can't be applied (a group has no pixels of its own)." : "This layer has no mask.");
    }
    private void MaskDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!_canvas.Apply(LayerOps.DeleteMask(_canvas.Document))) ShowNotice("This layer has no mask.");
    }
    private void LayerFlatten_Click(object sender, RoutedEventArgs e) =>
        _canvas.Apply(LayerOps.Flatten(_canvas.Document, _canvas.ReadComposite()));
    private void LayerUp_Click(object sender, RoutedEventArgs e) => _canvas.Apply(LayerOps.Move(_canvas.Document, +1));
    private void LayerDown_Click(object sender, RoutedEventArgs e) => _canvas.Apply(LayerOps.Move(_canvas.Document, -1));
    private void LayerSelectUp_Click(object sender, RoutedEventArgs e) => _canvas.SelectRelative(+1);
    private void LayerSelectDown_Click(object sender, RoutedEventArgs e) => _canvas.SelectRelative(-1);

    private void ShowNotice(string text) => StatusMessage.Text = text;

    /// <summary>Applies an edit; when nothing happened, says why (if given).</summary>
    private void Run(HistoryStep? step, string? whyNot = null)
    {
        if (!_canvas.Apply(step) && whyNot != null) ShowNotice(whyNot);
    }
    private void Undo_Click(object sender, RoutedEventArgs e) => _canvas.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _canvas.Redo();
    private void Fit_Click(object sender, RoutedEventArgs e) => _canvas.Fit();
    private void Actual_Click(object sender, RoutedEventArgs e) => _canvas.ActualPixels();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => _canvas.ZoomBy(1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => _canvas.ZoomBy(0.8);
    private void RotLeft_Click(object sender, RoutedEventArgs e) => _canvas.RotateBy(-15);
    private void RotRight_Click(object sender, RoutedEventArgs e) => _canvas.RotateBy(15);
    private void RotReset_Click(object sender, RoutedEventArgs e) => _canvas.ResetRotation();
    private void Mirror_Click(object sender, RoutedEventArgs e) => _canvas.ToggleMirror();

    private void Ink_Click(object sender, RoutedEventArgs e)
    {
        _host.UseWinTab(false);
        InkItem.IsChecked = true;
        WinTabItem.IsChecked = false;
    }

    private void WinTab_Click(object sender, RoutedEventArgs e)
    {
        bool ok = _host.UseWinTab(true);
        InkItem.IsChecked = !ok;
        WinTabItem.IsChecked = ok;
        if (!ok) MessageBox.Show(this, _host.WinTabStatus, "WinTab", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "B  brush        E  eraser (or flip the pen)        I  pick colour (or hold Alt / right-click)\n" +
        "H  hand          hold Space  move the view        hold R  rotate the view\n" +
        "[  ]  brush size        Shift+[  ]  hardness        Esc  cancel the stroke\n" +
        "Wheel  zoom at cursor        Shift+wheel  rotate        middle mouse  move the view\n" +
        "Ctrl+0  fit        Ctrl+1  100 %        4 / 6  rotate 15°        5  reset rotation        Shift+M  mirror view\n" +
        "Ctrl+Z  undo        Ctrl+Shift+Z / Ctrl+Y  redo\n" +
        "Ctrl+Shift+N  new layer        Ctrl+J  duplicate layer        Ctrl+E  merge down\n" +
        "Ctrl+[  ]  move layer        Alt+[  ]  select layer below / above\n" +
        "M  rectangle / ellipse selection        L  lasso / polygon lasso        W  magic wand        Shift adds, Alt subtracts\n" +
        "Ctrl+A  select all        Ctrl+D  deselect        Ctrl+Shift+I  invert        Shift+F6  feather        Del  delete        Alt+Backspace  fill\n" +
        "Ctrl+X / C / V  cut / copy / paste as new layer        Ctrl+Shift+C  copy merged\n" +
        "V  move (arrows nudge)        Ctrl+T  free transform (Enter applies, Esc cancels)        C  crop        Ctrl+Alt+C  canvas size        Ctrl+Alt+I  image size\n" +
        "Ctrl+N  new        Ctrl+O  open        Ctrl+S  save        Ctrl+Shift+S  save as        Ctrl+Shift+E  export",
        "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.None);

    private void About_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        $"BadPIX {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} (pre-alpha)\nEdit light. Paint worlds.\n\n" +
        "A Bad Ideas Works production.\nhttps://github.com/badsadcode/BadPIX",
        "About BadPIX", MessageBoxButton.OK, MessageBoxImage.None);
}
