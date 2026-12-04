// Adapted from BadCUT (github.com/badsadcode/BadCUT, src/BadCut.App/MainWindow.Maximize.cs @ 0f7e5bb), Bad Ideas Works.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace BadPix.App;

/// <summary>
/// Maximizing a window that draws its own title bar (WPF WindowChrome). Windows maximizes it 8 px larger than the
/// usable screen on every side (the resize borders hang off-screen), and WindowChrome insists on that: answering
/// WM_GETMINMAXINFO / WM_WINDOWPOSCHANGING with the work area was measured to have no effect (2026-12-02).
///
/// So we keep Windows' rectangle and pad the content by the overhang we actually MEASURE (window rect vs the monitor's
/// work area, per side), converted to WPF units. Exact at any DPI, on any monitor, wherever the taskbar is.
/// Known limitation: Alt+Print Screen captures the whole window rectangle, so it still includes those few pixels of
/// whatever is next to the window (another monitor, the taskbar). Win+Shift+S captures exactly what you select.
/// </summary>
public partial class MainWindow
{
    private void HookMaximizedPadding()
    {
        StateChanged += (_, _) => UpdateMaximizedPadding();
        SizeChanged += (_, _) => { if (WindowState == WindowState.Maximized) UpdateMaximizedPadding(); };   // moved between monitors
    }

    private void UpdateMaximizedPadding()
    {
        if (WindowState != WindowState.Maximized) { RootGrid.Margin = new Thickness(0); return; }
        var hwnd = new WindowInteropHelper(this).Handle;
        var source = PresentationSource.FromVisual(this);
        if (hwnd == IntPtr.Zero || source?.CompositionTarget == null || !GetWindowRect(hwnd, out var win)) return;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref info)) return;
        var work = info.rcWork;

        // Overhang in device pixels per side, then to WPF's device-independent units.
        var toDip = source.CompositionTarget.TransformFromDevice;
        var topLeft = toDip.Transform(new Point(Math.Max(0, work.Left - win.Left), Math.Max(0, work.Top - win.Top)));
        var bottomRight = toDip.Transform(new Point(Math.Max(0, win.Right - work.Right), Math.Max(0, win.Bottom - work.Bottom)));
        RootGrid.Margin = new Thickness(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
    }

    // ------------------------------------------------------------------ Win32

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
}
