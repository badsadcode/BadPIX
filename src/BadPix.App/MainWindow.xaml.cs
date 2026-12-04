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

        Picker.ColorChanged += c => _canvas.Brush = _canvas.Brush with { Color = (c.R, c.G, c.B) };
        _canvas.ColorPicked += c => Picker.SetColor(Color.FromRgb(c.R, c.G, c.B));
        _canvas.ViewChanged += UpdateStatus;
        _canvas.PointerMoved += UpdateStatus;
        _canvas.DocumentEdited += OnDocumentEdited;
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
        Closed += (_, _) => { _canvas.Dispose(); _renderer.Dispose(); _gpu.Dispose(); };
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
            if (openPath != null) OpenFile(openPath);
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
        _canvas.Tool = sender == EraserTool ? CanvasTool.Eraser : sender == PickTool ? CanvasTool.Eyedropper
            : sender == HandTool ? CanvasTool.Hand : sender == RotateTool ? CanvasTool.Rotate : CanvasTool.Brush;
        ToolName.Text = _canvas.Tool switch
        {
            CanvasTool.Eraser => "Eraser", CanvasTool.Eyedropper => "Pick colour", CanvasTool.Hand => "Hand", CanvasTool.Rotate => "Rotate view",
            _ => "Brush",
        };
        _host.Invalidate();
    }

    private void SelectTool(RadioButton b) => b.IsChecked = true;

    // ------------------------------------------------------------------ keyboard

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return; // typing a hex colour
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = mods.HasFlag(ModifierKeys.Control), shift = mods.HasFlag(ModifierKeys.Shift);

        // Held keys: temporary tools.
        if (key == Key.Space && !ctrl) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Hand; e.Handled = true; return; }
        if (key == Key.R && !ctrl) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Rotate; e.Handled = true; return; }
        if (key is Key.LeftAlt or Key.RightAlt) { if (!e.IsRepeat) _canvas.TemporaryTool = CanvasTool.Eyedropper; e.Handled = true; return; }

        e.Handled = true;
        switch (key)
        {
            case Key.Z when ctrl && shift: case Key.Y when ctrl: _canvas.Redo(); break;
            case Key.Z when ctrl: _canvas.Undo(); break;
            case Key.N when ctrl: New_Click(this, e); break;
            case Key.O when ctrl: Open_Click(this, e); break;
            case Key.E when ctrl && shift: case Key.S when ctrl && shift: Export_Click(this, e); break;
            case Key.D0 or Key.NumPad0 when ctrl: _canvas.Fit(); break;
            case Key.D1 or Key.NumPad1 when ctrl: _canvas.ActualPixels(); break;
            case Key.OemPlus or Key.Add when ctrl: _canvas.ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract when ctrl: _canvas.ZoomBy(0.8); break;
            case Key.B: SelectTool(BrushTool); break;
            case Key.E: SelectTool(EraserTool); break;
            case Key.I: SelectTool(PickTool); break;
            case Key.H: SelectTool(HandTool); break;
            case Key.M: _canvas.ToggleMirror(); break;
            case Key.D4 or Key.NumPad4: _canvas.RotateBy(-15); break;
            case Key.D6 or Key.NumPad6: _canvas.RotateBy(15); break;
            case Key.D5 or Key.NumPad5: _canvas.ResetRotation(); break;
            case Key.OemOpenBrackets when shift: Option(b => b with { Hardness = Math.Max(0, b.Hardness - 0.1f) }); break;
            case Key.OemCloseBrackets when shift: Option(b => b with { Hardness = Math.Min(1, b.Hardness + 0.1f) }); break;
            case Key.OemOpenBrackets: Option(b => b with { Size = Math.Max(SizeMin, MathF.Round(b.Size / 1.15f, 1)) }); break;
            case Key.OemCloseBrackets: Option(b => b with { Size = Math.Min(SizeMax, MathF.Round(b.Size * 1.15f + 0.5f, 1)) }); break;
            case Key.Escape: _canvas.CancelStroke(); break;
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
        StatusDoc.Text = $"{doc.Width} × {doc.Height} px · 8-bit RGBA";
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

    // ------------------------------------------------------------------ files

    private bool ConfirmDiscard()
    {
        if (_canvas.Document.History.Revision == _savedRevision) return true;
        var r = MessageBox.Show(this, $"\"{_canvas.Document.Title}\" has changes that haven't been exported. Export them first?",
            "BadPIX", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        return r == MessageBoxResult.No || ExportWithDialog();
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new NewDocumentWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        SetDocument(Document.CreateBlank(dlg.PixelWidth, dlg.PixelHeight, dlg.Transparent ? null : (255, 255, 255)), []);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = ImageFiles.OpenFilter, Title = "Open an image" };
        if (dlg.ShowDialog(this) == true) OpenFile(dlg.FileName);
    }

    private void OpenFile(string path)
    {
        try
        {
            var loaded = ImageFiles.Load(path);
            SetDocument(loaded.Document, loaded.Notes);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't open the image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetDocument(Document doc, IReadOnlyList<string> notes)
    {
        try { _canvas.SetDocument(doc); }
        catch (NotSupportedException ex)
        {
            MessageBox.Show(this, ex.Message, "Canvas too large", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _savedRevision = doc.History.Revision;
        StatusMessage.Text = string.Join("  ", notes);
        OnDocumentEdited();
    }

    private void Export_Click(object sender, RoutedEventArgs e) => ExportWithDialog();

    private bool ExportWithDialog()
    {
        var doc = _canvas.Document;
        var dlg = new SaveFileDialog
        {
            Filter = ImageFiles.ExportFilter, Title = "Export image",
            FileName = Path.GetFileNameWithoutExtension(doc.FilePath ?? "Untitled") + ".png",
            InitialDirectory = doc.FilePath != null ? Path.GetDirectoryName(doc.FilePath) : null,
        };
        if (dlg.ShowDialog(this) != true) return false;
        try
        {
            ImageFiles.Export(doc, dlg.FileName);
            doc.FilePath = dlg.FileName;
            _savedRevision = doc.History.Revision;
            StatusMessage.Text = $"Exported {Path.GetFileName(dlg.FileName)}" +
                (Path.GetExtension(dlg.FileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".bmp" ? " (flattened on white: this format has no transparency)" : "");
            OnDocumentEdited();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't export", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmDiscard()) e.Cancel = true;
    }

    // ------------------------------------------------------------------ menu handlers

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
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
        "Ctrl+0  fit        Ctrl+1  100 %        4 / 6  rotate 15°        5  reset rotation        M  mirror view\n" +
        "Ctrl+Z  undo        Ctrl+Shift+Z / Ctrl+Y  redo\n" +
        "Ctrl+N  new        Ctrl+O  open        Ctrl+Shift+E  export",
        "Keyboard shortcuts", MessageBoxButton.OK, MessageBoxImage.None);

    private void About_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        $"BadPIX {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} (pre-alpha)\nEdit light. Paint worlds.\n\n" +
        "A Bad Ideas Works production.\nhttps://github.com/badsadcode/BadPIX",
        "About BadPIX", MessageBoxButton.OK, MessageBoxImage.None);
}
