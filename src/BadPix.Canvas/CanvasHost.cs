using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BadPix.Core;
using BadPix.Gpu;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BadPix.Canvas;

public enum PointerButton { Primary, Secondary, Middle }

/// <summary>What the canvas window reports to whoever handles tools (<see cref="CanvasController"/>). Positions are canvas-window pixels.</summary>
public interface ICanvasInput
{
    void PointerDown(InputSample s, PointerButton button);
    void PointerMove(InputSample s, bool pressed);
    void PointerUp(InputSample s, PointerButton button);
    void PointerLeave();
    void Wheel(double x, double y, int delta, bool ctrl, bool shift);
    void Cancel();
}

/// <summary>
/// The canvas window (docs/ARCHITECTURE.md §3): a native child window inside WPF with its own DXGI flip-model swap
/// chain and window procedure, so pen input arrives as raw WM_POINTER messages with every sample, and frames are
/// presented without going through WPF. Rendering happens only when something changed.
/// </summary>
public sealed class CanvasHost : HwndHost
{
    private readonly CanvasRenderer _renderer;
    private nint _hwnd;
    private IDXGISwapChain2? _swap;
    private ID3D11RenderTargetView? _rtv;
    private nint _waitable;
    private int _width, _height;
    private bool _dirty = true, _mouseTracked, _penInContact, _mouseCaptured;
    private PointerButton _penButton;
    private uint _penPointer;
    private WinTab? _winTab;
    private bool _winTabProximity;
    private long _oldestUnpresentedSample, _currentSampleTicks;
    private readonly Queue<(long At, double Ms)> _latencies = new();
    private int _traceUpdates;

    public CanvasHost(CanvasRenderer renderer) => _renderer = renderer;

    public ICanvasInput? Input { get; set; }
    /// <summary>Called on every frame that needs drawing: draw into the target (width, height in pixels).</summary>
    public Action<ID3D11RenderTargetView, int, int>? RenderFrame { get; set; }

    public int PixelWidth => _width;
    public int PixelHeight => _height;

    public InputBackend PenBackend { get; private set; } = InputBackend.WindowsInk;
    public string WinTabStatus { get; private set; } = "Off (choose it in the Pen menu).";
    public string? WinTabDevice => _winTab?.DeviceName;

    /// <summary>
    /// Input sample → Present() over the last second, in ms (software-measured; the display adds its own delay).
    /// Only frames that showed something new from the pen or mouse count.
    /// </summary>
    public (double Average, double Worst, int Frames) InputToPresent
    {
        get
        {
            long cutoff = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
            while (_latencies.Count > 0 && _latencies.Peek().At < cutoff) _latencies.Dequeue();
            if (_latencies.Count == 0) return (0, 0, 0);
            return (_latencies.Average(l => l.Ms), _latencies.Max(l => l.Ms), _latencies.Count);
        }
    }
    public double LastFrameMs { get; private set; }

    /// <summary>Every raw input sample, for the pen diagnostics (count, rate, values).</summary>
    public event Action<InputSample>? RawSample;

    /// <summary>
    /// Asks for a new frame. If this was caused by the input sample being processed right now, the time from that sample
    /// to the frame's Present() is measured (samples that don't change the picture don't count).
    /// </summary>
    public void Invalidate()
    {
        _dirty = true;
        if (_currentSampleTicks != 0 && _oldestUnpresentedSample == 0) _oldestUnpresentedSample = _currentSampleTicks;
    }

    /// <summary>Switches between Windows Ink and WinTab. Returns false (and keeps Windows Ink) if WinTab can't start.</summary>
    public bool UseWinTab(bool on)
    {
        if (!on)
        {
            _winTab?.Dispose();
            _winTab = null;
            PenBackend = InputBackend.WindowsInk;
            WinTabStatus = "Off.";
            return true;
        }
        if (_winTab != null) return true;
        _winTab = WinTab.TryOpen(_hwnd, out var reason);
        WinTabStatus = _winTab != null ? $"On: {_winTab.DeviceName} (experimental)." : reason;
        PenBackend = _winTab != null ? InputBackend.WinTab : InputBackend.WindowsInk;
        return _winTab != null;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _hwnd = Native.CreateWindowEx(0, Native.EnsureCanvasClass(), "BadPIX canvas",
            Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS,
            0, 0, 1, 1, hwndParent.Handle, 0, Native.GetModuleHandle(null), 0);
        if (_hwnd == 0) throw new System.ComponentModel.Win32Exception();
        CreateSwapChain();
        CompositionTarget.Rendering += OnRendering;
        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        CompositionTarget.Rendering -= OnRendering;
        _winTab?.Dispose();
        _rtv?.Dispose();
        _swap?.Dispose();
        Native.DestroyWindow(hwnd.Handle);
    }

    // ------------------------------------------------------------------ swap chain & frames

    private void CreateSwapChain()
    {
        using var factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        var desc = new SwapChainDescription1
        {
            Width = 1, Height = 1, Format = Format.B8G8R8A8_UNorm, BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput, SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        using var sc1 = factory.CreateSwapChainForHwnd(_renderer.Gpu.Device, _hwnd, desc);
        factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAltEnter);
        _swap = sc1.QueryInterface<IDXGISwapChain2>();
        _swap.MaximumFrameLatency = 1;
        _waitable = _swap.FrameLatencyWaitableObject;
        _width = _height = 1;
    }

    private void Resize(int w, int h)
    {
        if (_swap == null || w <= 0 || h <= 0 || (w == _width && h == _height)) return;
        _rtv?.Dispose();
        _rtv = null;
        _renderer.Gpu.Context.ClearState();
        _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject);
        _width = w; _height = h;
        _dirty = true;
        SizeChanged?.Invoke();
    }

    /// <summary>The canvas window changed size (in pixels).</summary>
    public new event Action? SizeChanged;

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_dirty || _swap == null || RenderFrame == null || _width < 2 || _height < 2) return;
        _dirty = false;
        long t0 = Stopwatch.GetTimestamp();
        Native.WaitForSingleObjectEx(_waitable, 100, true);
        if (_rtv == null)
        {
            using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
            _rtv = _renderer.Gpu.Device.CreateRenderTargetView(back);
        }
        RenderFrame(_rtv, _width, _height);
        _swap.Present(1, PresentFlags.None);
        long t1 = Stopwatch.GetTimestamp();
        LastFrameMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        if (_oldestUnpresentedSample != 0)
        {
            _latencies.Enqueue((t1, (t1 - _oldestUnpresentedSample) * 1000.0 / Stopwatch.Frequency));
            _oldestUnpresentedSample = 0;
        }
    }

    /// <summary>Records a sample for diagnostics; the handlers called right after it may <see cref="Invalidate"/>.</summary>
    private void NoteSample(in InputSample s)
    {
        _currentSampleTicks = s.TimestampTicks;
        RawSample?.Invoke(s);
    }

    // ------------------------------------------------------------------ input

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (InputTrace.Enabled && (InputTrace.Interesting(msg) || msg == Native.WM_POINTERUPDATE && _traceUpdates++ % 20 == 0))
            InputTrace.Write("canvas", $"{InputTrace.Name(msg)} {(msg is >= 0x0245 and <= 0x024C ? InputTrace.Pointer(wParam) : $"lp={lParam:X}")} penContact={_penInContact} mouseCap={_mouseCaptured}");
        try { return HandleMessage(msg, wParam, lParam, ref handled); }
        finally { _currentSampleTicks = 0; }
    }

    private nint HandleMessage(int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_SIZE:
                Resize(Native.LoWord(lParam) & 0xFFFF, Native.HiWord(lParam) & 0xFFFF);
                break;
            case Native.WM_ERASEBKGND:
                handled = true;
                return 1;
            case Native.WM_MOUSEACTIVATE:
                // Clicking the canvas must not steal keyboard focus from the WPF window (shortcuts live there).
                _winTab?.Activate();
                handled = true;
                return Native.MA_NOACTIVATE;
            case Native.WM_SETCURSOR:
                if (Native.LoWord(lParam) == 1 /* HTCLIENT */)
                {
                    Native.SetCursor(CursorProvider?.Invoke() ?? Native.LoadCursor(0, Native.IDC_ARROW));
                    handled = true;
                    return 1;
                }
                break;
            case Native.WM_POINTERDOWN or Native.WM_POINTERUPDATE or Native.WM_POINTERUP or Native.WM_POINTERCAPTURECHANGED:
                handled = OnPointer(msg, wParam);
                // Handled pointer messages never become mouse messages, so Windows doesn't send WM_SETCURSOR for the
                // pen: without this the cursor kept whatever it last was outside the canvas (e.g. a splitter's ↔).
                if (handled && msg != Native.WM_POINTERCAPTURECHANGED) Native.SetCursor(CursorProvider?.Invoke() ?? Native.LoadCursor(0, Native.IDC_ARROW));
                if (handled) return 0;
                break;
            case Native.WM_POINTERLEAVE:
                if (IsPen(wParam)) { Input?.PointerLeave(); handled = true; return 0; }
                break;
            case WinTab.WT_PACKET:
                OnWinTabPacket(wParam, lParam);
                handled = true;
                return 0;
            case WinTab.WT_PROXIMITY:
                _winTabProximity = Native.LoWord(lParam) != 0;
                if (!_winTabProximity) Input?.PointerLeave();
                handled = true;
                return 0;
            case Native.WM_MOUSEMOVE or Native.WM_LBUTTONDOWN or Native.WM_LBUTTONUP or Native.WM_RBUTTONDOWN or Native.WM_RBUTTONUP
                or Native.WM_MBUTTONDOWN or Native.WM_MBUTTONUP:
                OnMouse(msg, lParam);
                handled = true;
                return 0;
            case Native.WM_CAPTURECHANGED:
                if (lParam != _hwnd) OnCaptureLost();
                break;
            case Native.WM_MOUSELEAVE:
                _mouseTracked = false;
                if (!_penInContact) Input?.PointerLeave();
                handled = true;
                return 0;
            case Native.WM_MOUSEWHEEL or Native.WM_MOUSEHWHEEL:
            {
                var p = new Native.POINT { X = Native.LoWord(lParam), Y = Native.HiWord(lParam) };
                var origin = ClientOrigin();
                int keys = Native.LoWord(wParam);
                // Windows (and many mouse drivers) turn Shift+wheel into a horizontal wheel: treat both as "rotate".
                bool shift = msg == Native.WM_MOUSEHWHEEL || (keys & Native.MK_SHIFT) != 0 || Native.GetKeyState(0x10) < 0;
                int delta = Native.HiWord(wParam) * (msg == Native.WM_MOUSEHWHEEL ? -1 : 1);
                Input?.Wheel(p.X - origin.X, p.Y - origin.Y, delta, (keys & Native.MK_CONTROL) != 0, shift);
                handled = true;
                return 0;
            }
        }
        return 0;
    }

    /// <summary>Which cursor to show over the canvas (null = none, e.g. when the brush outline is drawn).</summary>
    public Func<nint?>? CursorProvider { get; set; }

    internal static nint CursorFor(CanvasCursor c) => CustomCursor(c) ?? c switch
    {
        CanvasCursor.None => 0,
        CanvasCursor.Cross => Native.LoadCursor(0, Native.IDC_CROSS),
        CanvasCursor.Move => Native.LoadCursor(0, Native.IDC_SIZEALL),
        CanvasCursor.Hand => Native.LoadCursor(0, Native.IDC_HAND),
        CanvasCursor.SizeWE => Native.LoadCursor(0, Native.IDC_SIZEWE),
        CanvasCursor.SizeNS => Native.LoadCursor(0, Native.IDC_SIZENS),
        CanvasCursor.SizeNWSE => Native.LoadCursor(0, Native.IDC_SIZENWSE),
        CanvasCursor.SizeNESW => Native.LoadCursor(0, Native.IDC_SIZENESW),
        CanvasCursor.Rotate => Native.LoadCursor(0, Native.IDC_SIZEALL),   // until the app hands us its own
        CanvasCursor.Pick or CanvasCursor.Crop => Native.LoadCursor(0, Native.IDC_CROSS),
        _ => Native.LoadCursor(0, Native.IDC_ARROW),
    };

    private static readonly Dictionary<CanvasCursor, nint> Custom = [];

    /// <summary>The app's own cursor for <paramref name="which"/> (drawn from our icon set), used instead of Windows' one.</summary>
    public static void SetCursor(CanvasCursor which, nint cursor) { lock (Custom) Custom[which] = cursor; }

    private static nint? CustomCursor(CanvasCursor c) { lock (Custom) return Custom.TryGetValue(c, out var h) ? h : null; }

    private static bool IsPen(nint wParam) => Native.GetPointerType((uint)Native.LoWord(wParam) & 0xFFFF, out var t) && t == Native.PT_PEN;

    private Native.POINT ClientOrigin()
    {
        var o = new Native.POINT();
        Native.ClientToScreen(_hwnd, ref o);
        return o;
    }

    private Native.POINTER_PEN_INFO[] _history = new Native.POINTER_PEN_INFO[64];

    /// <summary>Windows Ink pen input. Returns true when handled (which also stops Windows faking mouse messages from it).</summary>
    private bool OnPointer(int msg, nint wParam)
    {
        uint id = (uint)(wParam & 0xFFFF);
        if (!Native.GetPointerType(id, out var type)) return false;
        if (type == Native.PT_TOUCH) return true;   // touch gestures: not yet; swallow so a resting palm doesn't paint
        if (type != Native.PT_PEN) return false;     // mouse arrives as classic mouse messages
        if (PenBackend == InputBackend.WinTab) return true; // WinTab delivers this pen; ignore the duplicate

        if (msg == Native.WM_POINTERCAPTURECHANGED)
        {
            if (_penInContact) { _penInContact = false; Input?.Cancel(); }
            return true;
        }
        if (!Native.GetPointerInfo(id, out var info)) return false;
        uint count = Math.Max(1, info.historyCount);
        if (_history.Length < count) _history = new Native.POINTER_PEN_INFO[count];
        if (!Native.GetPointerPenInfoHistory(id, ref count, _history))
        {
            if (!Native.GetPointerPenInfo(id, out _history[0])) return false;
            count = 1;
        }
        bool haveRects = Native.GetPointerDeviceRects(info.sourceDevice, out var devRect, out var dispRect);
        var origin = ClientOrigin();

        // History comes newest first: replay oldest → newest so the stroke has every sample in order.
        for (int i = (int)count - 1; i >= 0; i--)
        {
            ref var pen = ref _history[i];
            var pi = pen.pointerInfo;
            double sx, sy;
            if (haveRects)
                (sx, sy) = PointerMath.HimetricToScreen(pi.ptHimetricLocation.X, pi.ptHimetricLocation.Y,
                    (devRect.Left, devRect.Top, devRect.Width, devRect.Height), (dispRect.Left, dispRect.Top, dispRect.Width, dispRect.Height));
            else
                (sx, sy) = (pi.ptPixelLocation.X, pi.ptPixelLocation.Y);

            var caps = InputCaps.Hover
                       | ((pen.penMask & Native.PEN_MASK_PRESSURE) != 0 ? InputCaps.Pressure : 0)
                       | ((pen.penMask & (Native.PEN_MASK_TILT_X | Native.PEN_MASK_TILT_Y)) != 0 ? InputCaps.Tilt : 0)
                       | ((pen.penMask & Native.PEN_MASK_ROTATION) != 0 ? InputCaps.Rotation : 0);
            bool eraser = (pen.penFlags & (Native.PEN_FLAG_ERASER | Native.PEN_FLAG_INVERTED)) != 0;
            var s = new InputSample(sx - origin.X, sy - origin.Y,
                (caps & InputCaps.Pressure) != 0 ? PointerMath.Pressure(pen.pressure) : 1f,
                pen.tiltX, pen.tiltY, pen.rotation,
                eraser ? PointerKind.Eraser : PointerKind.Pen, caps, InputBackend.WindowsInk,
                pi.PerformanceCount != 0 ? (long)pi.PerformanceCount : Stopwatch.GetTimestamp());
            NoteSample(s);

            if ((pi.pointerFlags & Native.POINTER_FLAG_CANCELED) != 0)
            {
                if (_penInContact) { _penInContact = false; Input?.Cancel(); }
                continue;
            }
            bool contact = (pi.pointerFlags & Native.POINTER_FLAG_INCONTACT) != 0;
            if (contact && !_penInContact)
            {
                _penInContact = true;
                _penPointer = id;
                _penButton = (pi.pointerFlags & Native.POINTER_FLAG_SECONDBUTTON) != 0 || (pen.penFlags & Native.PEN_FLAG_BARREL) != 0
                    ? PointerButton.Secondary : PointerButton.Primary;
                Input?.PointerDown(s, _penButton);
            }
            else if (contact) Input?.PointerMove(s, true);
            else if (_penInContact && id == _penPointer)
            {
                _penInContact = false;
                Input?.PointerUp(s, _penButton);
            }
            else Input?.PointerMove(s, false); // hovering
        }
        return true;
    }

    private void OnWinTabPacket(nint wParam, nint lParam)
    {
        if (_winTab?.ReadPacket(wParam, lParam) is not { } r) return;
        var origin = ClientOrigin();
        var s = r.Sample.WithPosition(r.Sample.X - origin.X, r.Sample.Y - origin.Y);
        NoteSample(s);
        if (r.Changed && r.Down) { _penInContact = true; Input?.PointerDown(s, PointerButton.Primary); }
        else if (r.Changed) { _penInContact = false; Input?.PointerUp(s, PointerButton.Primary); }
        else Input?.PointerMove(s, r.Down);
    }

    private void OnMouse(int msg, nint lParam)
    {
        // A button release ALWAYS lets go of the mouse capture, whatever else is going on. Before, a release that arrived
        // while the pen was busy was ignored, the canvas kept the capture, and every later mouse click (menus included)
        // went to the canvas: only the pen could reach the menus.
        bool isUp = msg is Native.WM_LBUTTONUP or Native.WM_RBUTTONUP or Native.WM_MBUTTONUP;
        // Not real mouse input: Windows fakes mouse messages from pen/touch (the pen already arrived as WM_POINTER or
        // WinTab), or a pen stroke owns the canvas, or the WinTab pen is moving the system cursor.
        bool notMouse = Native.IsFromPenOrTouch() || _penInContact || (PenBackend == InputBackend.WinTab && _winTabProximity);
        if (isUp)
        {
            // A release always ends a mouse drag we started; a stray release just frees the mouse.
            if (!_mouseCaptured)
            {
                if (Native.GetCapture() == _hwnd) Native.ReleaseCapture();
                return;
            }
        }
        else if (notMouse) return;
        if (!_mouseTracked)
        {
            var tme = new Native.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Native.TRACKMOUSEEVENT>(), dwFlags = Native.TME_LEAVE, hwndTrack = _hwnd };
            _mouseTracked = Native.TrackMouseEvent(ref tme);
        }
        var s = new InputSample(Native.LoWord(lParam), Native.HiWord(lParam), 1f, 0, 0, 0, PointerKind.Mouse, InputCaps.None,
            InputBackend.Mouse, Stopwatch.GetTimestamp());
        NoteSample(s);
        switch (msg)
        {
            case Native.WM_LBUTTONDOWN: Capture(); Input?.PointerDown(s, PointerButton.Primary); break;
            case Native.WM_RBUTTONDOWN: Capture(); Input?.PointerDown(s, PointerButton.Secondary); break;
            case Native.WM_MBUTTONDOWN: Capture(); Input?.PointerDown(s, PointerButton.Middle); break;
            case Native.WM_LBUTTONUP: Release(); Input?.PointerUp(s, PointerButton.Primary); break;
            case Native.WM_RBUTTONUP: Release(); Input?.PointerUp(s, PointerButton.Secondary); break;
            case Native.WM_MBUTTONUP: Release(); Input?.PointerUp(s, PointerButton.Middle); break;
            default: Input?.PointerMove(s, _mouseCaptured); break;
        }
    }

    private void Capture() { Native.SetCapture(_hwnd); _mouseCaptured = true; }
    private void Release() { _mouseCaptured = false; if (Native.GetCapture() == _hwnd) Native.ReleaseCapture(); }

    /// <summary>Someone else took the mouse capture (Alt+Tab, a dialog, a menu): end the mouse drag cleanly.</summary>
    private void OnCaptureLost()
    {
        if (!_mouseCaptured) return;
        _mouseCaptured = false;
        Input?.Cancel();
    }
}

public enum CanvasCursor { Arrow, None, Cross, Move, Hand, SizeWE, SizeNS, SizeNWSE, SizeNESW, Rotate, Pick, Crop }
