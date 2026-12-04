using System.Runtime.InteropServices;
using BadPix.Core;

namespace BadPix.Canvas;

/// <summary>
/// WinTab input: the older tablet API that many tablet drivers (especially unbranded ones) provide instead of, or better
/// than, Windows Ink. Loaded dynamically: when no driver installed wintab32.dll, <see cref="TryOpen"/> says so and the
/// canvas stays on Windows Ink.
///
/// STATUS: written against the WinTab 1.4 specification, not yet tested with a real WinTab driver (the development
/// machine's tablet uses Windows' built-in HID pen driver, which has no WinTab). Treat it as experimental.
/// </summary>
internal sealed class WinTab : IDisposable
{
    public const int WT_PACKET = 0x7FF0, WT_PROXIMITY = 0x7FF5;

    private const uint WTI_DEFSYSCTX = 4, WTI_DEVICES = 100, DVC_NAME = 1, DVC_NPRESSURE = 15, DVC_ORIENTATION = 17;
    private const uint CXO_SYSTEM = 0x1, CXO_MESSAGES = 0x4;
    private const uint PK_STATUS = 0x2, PK_TIME = 0x4, PK_CURSOR = 0x20, PK_BUTTONS = 0x40, PK_X = 0x80, PK_Y = 0x100,
        PK_NORMAL_PRESSURE = 0x400, PK_ORIENTATION = 0x1000;
    private const uint PacketData = PK_STATUS | PK_TIME | PK_CURSOR | PK_BUTTONS | PK_X | PK_Y | PK_NORMAL_PRESSURE | PK_ORIENTATION;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGCONTEXTW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 40)] public string lcName;
        public uint lcOptions, lcStatus, lcLocks, lcMsgBase, lcDevice, lcPktRate, lcPktData, lcPktMode, lcMoveMask, lcBtnDnMask, lcBtnUpMask;
        public int lcInOrgX, lcInOrgY, lcInOrgZ, lcInExtX, lcInExtY, lcInExtZ;
        public int lcOutOrgX, lcOutOrgY, lcOutOrgZ, lcOutExtX, lcOutExtY, lcOutExtZ;
        public uint lcSensX, lcSensY, lcSensZ;
        public int lcSysMode, lcSysOrgX, lcSysOrgY, lcSysExtX, lcSysExtY;
        public uint lcSysSensX, lcSysSensY;
    }

    [StructLayout(LayoutKind.Sequential)] private struct AXIS { public int axMin, axMax; public uint axUnits, axResolution; }

    // Field order follows the PK_ bit order of PacketData (that is how WinTab lays packets out).
    [StructLayout(LayoutKind.Sequential)]
    private struct PACKET
    {
        public uint pkStatus, pkTime, pkCursor, pkButtons;
        public int pkX, pkY;
        public uint pkNormalPressure;
        public int orAzimuth, orAltitude, orTwist;
    }

    private delegate uint WTInfoW(uint category, uint index, nint output);
    private delegate nint WTOpenW(nint hwnd, ref LOGCONTEXTW ctx, [MarshalAs(UnmanagedType.Bool)] bool enable);
    private delegate int WTClose(nint ctx);
    private delegate int WTPacket(nint ctx, uint serial, out PACKET pkt);
    private delegate int WTEnable(nint ctx, [MarshalAs(UnmanagedType.Bool)] bool enable);
    private delegate int WTOverlap(nint ctx, [MarshalAs(UnmanagedType.Bool)] bool toTop);

    private readonly nint _lib, _ctx;
    private readonly WTClose _close;
    private readonly WTPacket _packet;
    private readonly WTOverlap _overlap;
    private readonly LOGCONTEXTW _lc;
    private readonly int _pressureMax;
    private readonly bool _hasTilt;
    private bool _down;

    public string DeviceName { get; }
    public InputCaps Caps { get; }

    private WinTab(nint lib, nint ctx, LOGCONTEXTW lc, string name, int pressureMax, bool hasTilt, WTClose close, WTPacket packet, WTOverlap overlap)
    {
        _lib = lib; _ctx = ctx; _lc = lc; DeviceName = name; _pressureMax = Math.Max(1, pressureMax); _hasTilt = hasTilt;
        _close = close; _packet = packet; _overlap = overlap;
        Caps = InputCaps.Hover | (pressureMax > 0 ? InputCaps.Pressure : 0) | (hasTilt ? InputCaps.Tilt : 0);
    }

    public static WinTab? TryOpen(nint hwnd, out string reason)
    {
        if (!NativeLibrary.TryLoad("wintab32.dll", out var lib))
        {
            reason = "No WinTab driver installed (wintab32.dll not found). Windows Ink still works.";
            return null;
        }
        try
        {
            var info = Get<WTInfoW>(lib, "WTInfoW");
            var open = Get<WTOpenW>(lib, "WTOpenW");
            if (info(0, 0, 0) == 0) { reason = "The WinTab driver reports no tablet."; NativeLibrary.Free(lib); return null; }

            var lc = Read<LOGCONTEXTW>(info, WTI_DEFSYSCTX, 0);
            lc.lcName = "BadPIX";
            lc.lcOptions |= CXO_MESSAGES | CXO_SYSTEM;
            lc.lcPktData = PacketData;
            lc.lcPktMode = 0;
            lc.lcMoveMask = PacketData;
            lc.lcBtnUpMask = lc.lcBtnDnMask;
            // Packets in full tablet resolution, Y flipped to top-down; we map to the screen ourselves (sub-pixel).
            lc.lcOutOrgX = lc.lcInOrgX; lc.lcOutExtX = lc.lcInExtX;
            lc.lcOutOrgY = lc.lcInOrgY; lc.lcOutExtY = -lc.lcInExtY;

            var pressure = Read<AXIS>(info, WTI_DEVICES, DVC_NPRESSURE);
            var orientation = ReadArray<AXIS>(info, WTI_DEVICES, DVC_ORIENTATION, 3);
            bool tilt = orientation.Length == 3 && orientation[1].axResolution != 0;
            string name = ReadString(info, WTI_DEVICES, DVC_NAME);

            var ctx = open(hwnd, ref lc, true);
            if (ctx == 0) { reason = "The WinTab driver refused to open a context."; NativeLibrary.Free(lib); return null; }
            reason = "";
            return new WinTab(lib, ctx, lc, string.IsNullOrWhiteSpace(name) ? "WinTab tablet" : name.Trim(), pressure.axMax, tilt,
                Get<WTClose>(lib, "WTClose"), Get<WTPacket>(lib, "WTPacket"), Get<WTOverlap>(lib, "WTOverlap"));
        }
        catch (Exception ex)
        {
            reason = "WinTab failed: " + ex.Message;
            NativeLibrary.Free(lib);
            return null;
        }
    }

    /// <summary>Brings our context to the top (call when the canvas is activated) so the driver sends packets to us.</summary>
    public void Activate() => _overlap(_ctx, true);

    /// <summary>
    /// Reads the packet named by a WT_PACKET message. Returns the sample in screen pixels plus whether the tip is down.
    /// </summary>
    public (InputSample Sample, bool Down, bool Changed)? ReadPacket(nint wParam, nint lParam)
    {
        if (lParam != _ctx || _packet(_ctx, (uint)wParam, out var p) == 0) return null;
        double sx = _lc.lcSysOrgX + (p.pkX - _lc.lcOutOrgX) * (double)_lc.lcSysExtX / Math.Max(1, _lc.lcOutExtX);
        double sy = _lc.lcSysOrgY + (p.pkY - _lc.lcOutOrgY) * (double)_lc.lcSysExtY / Math.Max(1, Math.Abs(_lc.lcOutExtY));
        float pressure = Math.Clamp(p.pkNormalPressure / (float)_pressureMax, 0, 1);
        var (tx, ty) = _hasTilt ? PointerMath.WinTabTilt(p.orAzimuth, p.orAltitude) : (0f, 0f);
        bool down = (p.pkButtons & 1) != 0 || pressure > 0;
        bool changed = down != _down;
        _down = down;
        var s = new InputSample(sx, sy, pressure, tx, ty, 0, PointerKind.Pen, Caps, InputBackend.WinTab, System.Diagnostics.Stopwatch.GetTimestamp());
        return (s, down, changed);
    }

    public void Dispose()
    {
        _close(_ctx);
        NativeLibrary.Free(_lib);
    }

    private static T Get<T>(nint lib, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));

    private static T Read<T>(WTInfoW info, uint cat, uint idx) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var buf = Marshal.AllocHGlobal(size * 2);
        try { info(cat, idx, buf); return Marshal.PtrToStructure<T>(buf); }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static T[] ReadArray<T>(WTInfoW info, uint cat, uint idx, int n) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        var buf = Marshal.AllocHGlobal(size * n * 2);
        try
        {
            uint got = info(cat, idx, buf);
            int count = (int)Math.Min(n, got / size);
            var r = new T[count];
            for (int i = 0; i < count; i++) r[i] = Marshal.PtrToStructure<T>(buf + i * size);
            return r;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static string ReadString(WTInfoW info, uint cat, uint idx)
    {
        uint size = info(cat, idx, 0);
        if (size == 0) return "";
        var buf = Marshal.AllocHGlobal((int)size + 2);
        try { info(cat, idx, buf); return Marshal.PtrToStringUni(buf) ?? ""; }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
