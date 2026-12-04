using System.Runtime.InteropServices;

namespace BadPix.Canvas;

/// <summary>Win32 declarations the canvas needs (window, pointer input, cursor). Kept in one place on purpose.</summary>
internal static partial class Native
{
    public const int WM_SIZE = 0x0005, WM_SETCURSOR = 0x0020, WM_ERASEBKGND = 0x0014, WM_MOUSEACTIVATE = 0x0021;
    public const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E, WM_MOUSELEAVE = 0x02A3;
    public const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247, WM_POINTERENTER = 0x0249,
        WM_POINTERLEAVE = 0x024A, WM_POINTERCAPTURECHANGED = 0x024C;
    public const int MA_NOACTIVATE = 3, WM_CAPTURECHANGED = 0x0215;
    public const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPCHILDREN = 0x02000000, WS_CLIPSIBLINGS = 0x04000000;
    public const int MK_SHIFT = 0x4, MK_CONTROL = 0x8;
    public const uint TME_LEAVE = 0x2;

    public const uint PT_TOUCH = 2, PT_PEN = 3, PT_MOUSE = 4;
    public const uint POINTER_FLAG_INRANGE = 0x2, POINTER_FLAG_INCONTACT = 0x4, POINTER_FLAG_SECONDBUTTON = 0x20, POINTER_FLAG_CANCELED = 0x8000;
    public const uint PEN_FLAG_BARREL = 0x1, PEN_FLAG_INVERTED = 0x2, PEN_FLAG_ERASER = 0x4;
    public const uint PEN_MASK_PRESSURE = 0x1, PEN_MASK_ROTATION = 0x2, PEN_MASK_TILT_X = 0x4, PEN_MASK_TILT_Y = 0x8;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_INFO
    {
        public uint pointerType, pointerId, frameId, pointerFlags;
        public nint sourceDevice, hwndTarget;
        public POINT ptPixelLocation, ptHimetricLocation, ptPixelLocationRaw, ptHimetricLocationRaw;
        public uint dwTime, historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags, penMask, pressure, rotation;
        public int tiltX, tiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPointerType(uint pointerId, out uint pointerType);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPointerInfo(uint pointerId, out POINTER_INFO info);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO info);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPointerPenInfoHistory(uint pointerId, ref uint entriesCount, [Out] POINTER_PEN_INFO[] penInfo);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetPointerDeviceRects(nint device, out RECT pointerDeviceRect, out RECT displayRect);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClientToScreen(nint hwnd, ref POINT p);

    [LibraryImport("user32.dll")]
    public static partial nint SetCursor(nint cursor);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    public static partial nint LoadCursor(nint instance, nint name);

    public static readonly nint IDC_ARROW = 32512, IDC_CROSS = 32515, IDC_SIZEALL = 32646, IDC_HAND = 32649,
        IDC_SIZENWSE = 32642, IDC_SIZENESW = 32643, IDC_SIZEWE = 32644, IDC_SIZENS = 32645;

    [LibraryImport("user32.dll")]
    public static partial nint CreateCursor(nint instance, int xHotSpot, int yHotSpot, int width, int height, byte[] andPlane, byte[] xorPlane);

    [LibraryImport("user32.dll")]
    public static partial nint SetCapture(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReleaseCapture();

    [LibraryImport("user32.dll")]
    public static partial nint GetCapture();

    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    public static partial nint GetFocus();

    [LibraryImport("user32.dll")]
    public static partial nint GetMessageExtraInfo();

    /// <summary>
    /// True when the mouse message being handled was synthesised by Windows from pen or touch input
    /// (the documented MI_WP_SIGNATURE 0xFF515700 in the message's extra info).
    /// </summary>
    public static bool IsFromPenOrTouch() => ((long)GetMessageExtraInfo() & 0xFFFFFF00) == 0xFF515700;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TrackMouseEvent(ref TRACKMOUSEEVENT e);

    [LibraryImport("user32.dll")]
    public static partial short GetKeyState(int key);

    [LibraryImport("kernel32.dll")]
    public static partial uint WaitForSingleObjectEx(nint handle, uint ms, [MarshalAs(UnmanagedType.Bool)] bool alertable);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandle(string? name);

    public static int LoWord(nint v) => (short)((long)v & 0xFFFF);
    public static int HiWord(nint v) => (short)(((long)v >> 16) & 0xFFFF);
}

/// <summary>
/// Pure maths for pen coordinates, kept apart from Win32 so it can be tested. Windows reports a pen position in
/// HIMETRIC units of the digitiser (0.01 mm, much finer than a screen pixel); this maps it onto the screen with sub-pixel
/// precision, using the digitiser and display rectangles Windows gives for that device.
/// </summary>
public static class PointerMath
{
    public static (double X, double Y) HimetricToScreen(int hx, int hy,
        (int L, int T, int W, int H) device, (int L, int T, int W, int H) display)
    {
        if (device.W <= 0 || device.H <= 0) return (display.L, display.T);
        return (display.L + (hx - device.L) * (double)display.W / device.W,
                display.T + (hy - device.T) * (double)display.H / device.H);
    }

    /// <summary>Windows pen pressure (0..1024) to 0..1.</summary>
    public static float Pressure(uint raw) => Math.Clamp(raw / 1024f, 0f, 1f);

    /// <summary>
    /// WinTab orientation (azimuth and altitude in tenths of a degree, altitude 900 = upright) to tilt X/Y in degrees,
    /// the convention Windows Ink uses.
    /// </summary>
    public static (float TiltX, float TiltY) WinTabTilt(int azimuthTenths, int altitudeTenths)
    {
        double az = azimuthTenths / 10.0 * Math.PI / 180, alt = Math.Abs(altitudeTenths) / 10.0 * Math.PI / 180;
        double x = Math.Cos(alt) * Math.Sin(az), y = -Math.Cos(alt) * Math.Cos(az), z = Math.Sin(alt);
        return ((float)(Math.Atan2(x, z) * 180 / Math.PI), (float)(Math.Atan2(y, z) * 180 / Math.PI));
    }
}

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground, lpszMenuName, lpszClassName, hIconSm;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    public static partial ushort RegisterClassEx(ref WNDCLASSEXW wc);

    /// <summary>
    /// Registers the canvas window class once. Its window procedure is plain DefWindowProc: WPF's HwndHost subclasses the
    /// window and hands every message to our WndProc override first.
    /// </summary>
    public static string EnsureCanvasClass()
    {
        const string name = "BadPixCanvas";
        if (_registered) return name;
        var user32 = NativeLibrary.Load("user32.dll");
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = NativeLibrary.GetExport(user32, "DefWindowProcW"),
            hInstance = GetModuleHandle(null),
            lpszClassName = Marshal.StringToHGlobalUni(name), // lives for the whole process, on purpose
        };
        if (RegisterClassEx(ref wc) == 0 && Marshal.GetLastWin32Error() != 1410 /* already exists */)
            throw new System.ComponentModel.Win32Exception();
        _registered = true;
        return name;
    }

    private static bool _registered;
}
