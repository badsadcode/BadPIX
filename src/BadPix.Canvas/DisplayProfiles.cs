using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BadPix.Core;

namespace BadPix.Canvas;

/// <summary>
/// The colour profile Windows has for the monitor a window is on (Settings › Display › colour profile, or Colour
/// Management). Read when the window moves to another monitor. A monitor without a profile, or with one BadPIX can't
/// read, is treated as sRGB.
/// </summary>
public static class DisplayProfiles
{
    public sealed record Info(nint Monitor, string Device, ColorProfile Profile, string? Problem);

    public static Info ForWindow(nint hwnd)
    {
        nint mon = MonitorFromWindow(hwnd, 2 /* nearest */);
        var mi = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (mon == 0 || !GetMonitorInfo(mon, ref mi)) return new Info(mon, "", ColorProfile.Srgb, null);
        string device = mi.Device;
        nint dc = CreateDC("DISPLAY", device, null, 0);
        if (dc == 0) return new Info(mon, device, ColorProfile.Srgb, null);
        try
        {
            uint size = 260;
            var sb = new StringBuilder((int)size);
            if (!GetICMProfile(dc, ref size, sb)) return new Info(mon, device, ColorProfile.Srgb, null);
            string path = sb.ToString();
            try
            {
                var p = ColorProfile.Parse(File.ReadAllBytes(path));
                return new Info(mon, device, p.IsSrgb ? ColorProfile.Srgb : p, null);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return new Info(mon, device, ColorProfile.Srgb, $"The monitor's colour profile ({Path.GetFileName(path)}) can't be used: {ex.Message}");
            }
        }
        finally { DeleteDC(dc); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int L, T, R, B, WL, WT, WR, WB;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDCW")] private static extern nint CreateDC(string driver, string device, string? output, nint init);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetICMProfileW")] private static extern bool GetICMProfile(nint dc, ref uint size, StringBuilder name);
}
